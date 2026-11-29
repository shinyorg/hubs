using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace Shiny.UniversalHubs.DeviceTests.Runner;

/// <summary>
/// Forwards a local port to a port on a physical iPhone through macOS's usbmuxd - what iproxy does, without installing
/// it. The DevFlow agent only listens on the phone's loopback (and refuses non-loopback Host headers), so this is the
/// only way in: each connection to 127.0.0.1:<c>localPort</c> becomes a usbmuxd "Connect" to the phone's port, over USB
/// or the network pairing.
/// </summary>
public sealed class UsbmuxForwarder : IAsyncDisposable
{
    const string SocketPath = "/var/run/usbmuxd";
    const int PlistMessage = 8;

    readonly TcpListener listener;
    readonly CancellationTokenSource cts = new();
    readonly string udid;
    readonly int devicePort;
    int deviceId;
    Task? acceptLoop;


    UsbmuxForwarder(string udid, int deviceId, int localPort, int devicePort)
    {
        this.udid = udid;
        this.deviceId = deviceId;
        this.devicePort = devicePort;
        this.listener = new TcpListener(IPAddress.Loopback, localPort);
    }


    /// <summary>
    /// Starts forwarding 127.0.0.1:<paramref name="localPort"/> to <paramref name="devicePort"/> on the iPhone with
    /// this UDID. Throws when usbmuxd doesn't know the phone.
    /// </summary>
    public static async Task<UsbmuxForwarder> Start(string udid, int localPort, int devicePort, CancellationToken ct)
    {
        var deviceId = await FindDevice(udid, ct)
            ?? throw new InvalidOperationException($"usbmuxd doesn't list the iPhone {udid} - connect it over USB, or pair it for network debugging in Xcode");

        var forwarder = new UsbmuxForwarder(udid, deviceId, localPort, devicePort);
        forwarder.listener.Start();
        forwarder.acceptLoop = forwarder.Accept(forwarder.cts.Token);
        return forwarder;
    }


    async Task Accept(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await this.listener.AcceptTcpClientAsync(ct);
                _ = this.Pipe(client, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }


    async Task Pipe(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var device = await this.Connect(ct);
                await using var deviceStream = new NetworkStream(device, ownsSocket: false);
                await using var clientStream = client.GetStream();

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var up = clientStream.CopyToAsync(deviceStream, linked.Token);
                var down = deviceStream.CopyToAsync(clientStream, linked.Token);
                await Task.WhenAny(up, down);
                linked.Cancel();
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
                // the phone's app isn't listening yet, or one side hung up - the client sees a closed connection and retries
            }
        }
    }


    // usbmuxd hands out a new device id each time the phone reconnects (unplugged, or moved from USB to the network) -
    // look it up again when the one we have stops working
    async Task<Socket> Connect(CancellationToken ct)
    {
        try
        {
            return await ConnectToDevice(this.deviceId, this.devicePort, ct);
        }
        catch (InvalidOperationException)
        {
            var current = await FindDevice(this.udid, ct);
            if (current == null || current == this.deviceId)
                throw;

            this.deviceId = current.Value;
            return await ConnectToDevice(current.Value, this.devicePort, ct);
        }
    }


    static async Task<int?> FindDevice(string udid, CancellationToken ct)
    {
        using var socket = await Open(ct);
        await Send(socket, Plist(new() { ["MessageType"] = "ListDevices" }), ct);
        var reply = await Receive(socket, ct);

        var wanted = udid.Replace("-", "", StringComparison.Ordinal);
        return reply.Element("dict") is { } root && Value(root, "DeviceList") is XElement { Name.LocalName: "array" } list
            ? list.Elements("dict")
                .Where(d => Value(d, "Properties") is XElement p && (Value(p, "SerialNumber") as XElement)?.Value.Replace("-", "", StringComparison.Ordinal).Equals(wanted, StringComparison.OrdinalIgnoreCase) == true)
                .Select(d => (int?)Int32.Parse(((XElement)Value(d, "DeviceID")!).Value, System.Globalization.CultureInfo.InvariantCulture))
                .FirstOrDefault()
            : null;
    }


    static async Task<Socket> ConnectToDevice(int deviceId, int port, CancellationToken ct)
    {
        var socket = await Open(ct);
        try
        {
            // usbmuxd wants the port in network byte order, carried in a plist integer
            var swapped = (ushort)((port << 8 | port >> 8) & 0xFFFF);
            await Send(socket, Plist(new() { ["MessageType"] = "Connect", ["DeviceID"] = deviceId, ["PortNumber"] = (int)swapped }), ct);
            var reply = await Receive(socket, ct);
            var number = reply.Element("dict") is { } root ? (Value(root, "Number") as XElement)?.Value : null;
            if (number != "0")
                throw new InvalidOperationException($"usbmuxd refused the connection to port {port} (result {number})");

            return socket;   // from here on the socket is a raw pipe to the phone's port
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }


    static async Task<Socket> Open(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), ct);
        return socket;
    }


    static string Plist(Dictionary<string, object> values)
    {
        values["ClientVersionString"] = "uht-runner";
        values["ProgName"] = "uht-runner";
        var dict = new XElement("dict", values.SelectMany(kv => new[]
        {
            new XElement("key", kv.Key),
            kv.Value is int i ? new XElement("integer", i) : new XElement("string", kv.Value)
        }));
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n"
            + new XElement("plist", new XAttribute("version", "1.0"), dict);
    }


    // header: length (incl. header), version 1, message type 8 (plist), tag - all little endian
    static async Task Send(Socket socket, string plist, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(plist);
        var packet = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0), (uint)packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), PlistMessage);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), 1);
        body.CopyTo(packet, 16);
        await socket.SendAsync(packet, SocketFlags.None, ct);
    }


    static async Task<XElement> Receive(Socket socket, CancellationToken ct)
    {
        var header = await ReadExactly(socket, 16, ct);
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(header);
        var body = await ReadExactly(socket, length - 16, ct);
        return XDocument.Parse(Encoding.UTF8.GetString(body), LoadOptions.None).Root!;
    }


    static async Task<byte[]> ReadExactly(Socket socket, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, ct);
            if (n == 0)
                throw new IOException("usbmuxd closed the connection");
            read += n;
        }
        return buffer;
    }


    // the element after <key>name</key> in a plist dict
    static object? Value(XElement dict, string key)
        => dict.Elements("key").FirstOrDefault(k => k.Value == key)?.ElementsAfterSelf().FirstOrDefault();


    public async ValueTask DisposeAsync()
    {
        this.cts.Cancel();
        this.listener.Stop();
        if (this.acceptLoop != null)
            await this.acceptLoop;
    }
}
