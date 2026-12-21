namespace Shiny.UniversalHubs;

/// <summary>
/// A device this one has paired with
/// </summary>
/// <param name="Id">Worked out from the device's key, which it proves it has each time it connects - safe to know it by</param>
/// <param name="Name">What it called itself when it paired. Its own word: for people to read, not to decide by.</param>
public sealed record PairedDevice(string Id, string Name, DateTimeOffset PairedAt);


/// <summary>
/// The devices this one has paired with, as a host or as a client. In the container once either side uses pairing.
/// </summary>
public interface IHubPairings
{
    /// <summary>
    /// This device's own id, as the devices it pairs with know it
    /// </summary>
    Task<string> GetId(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PairedDevice>> GetAll(CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets a device and disconnects it. To connect again it has to pair again. False when it wasn't paired.
    /// </summary>
    Task<bool> Forget(string id, CancellationToken cancellationToken = default);
}


/// <summary>
/// Where this device's private keys are kept. Put one in the container for pairing, over the platform's secure storage
/// (Keychain, Keystore) where there is one. <see cref="HubKeyFiles"/> keeps them in files.
/// </summary>
public interface IHubKeyStore
{
    /// <summary>
    /// What was saved under a name - null when nothing was. Throw when it is there and can't be read.
    /// </summary>
    ValueTask<byte[]?> Load(string name, CancellationToken cancellationToken);

    ValueTask Save(string name, byte[] value, CancellationToken cancellationToken);
}


/// <summary>
/// Keeps keys in files only this user can read, in a folder of the app's own. On a phone the platform's secure storage is
/// better: files can end up in a backup.
/// </summary>
public sealed class HubKeyFiles(string directory) : IHubKeyStore
{
    public async ValueTask<byte[]?> Load(string name, CancellationToken cancellationToken)
    {
        var path = this.PathOf(name);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : null;
    }


    public async ValueTask Save(string name, byte[] value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        var path = this.PathOf(name);
        Directory.CreateDirectory(directory);

        // written beside it and moved over: a crash halfway leaves the old keys
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var file = new FileStream(temp, options))
                await file.WriteAsync(value, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }


    string PathOf(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Any(x => !Char.IsAsciiLetterOrDigit(x) && x is not ('-' or '_')))
            throw new ArgumentException($"'{name}' can't be the name of a key", nameof(name));
        return Path.Combine(directory, name + ".key");
    }
}


/// <summary>
/// Two devices couldn't pair, or a paired one couldn't prove who it is
/// </summary>
public class HubPairingException : HubException
{
    public HubPairingException(string message) : base(message) { }
    public HubPairingException(string message, Exception? inner) : base(message, inner) { }
}


/// <summary>
/// How this side pairs - see <c>server.Pairing(...)</c> and the client's <c>o.Pairing(...)</c>
/// </summary>
public sealed class HubPairingBuilder
{
    internal HubPairingSettings Settings { get; } = new();

    /// <summary>
    /// Asks the person whether the other device shows the same code. Required. Both sides ask at the same time, once for each
    /// two devices. Return true only when a person compared the codes: it is the one thing that keeps out someone in between.
    /// The token is cancelled when the answer no longer matters - close the question then.
    /// <code>
    /// p.Confirm((device, code, ct) =&gt; ui.Ask($"Does {device} show {code}?", ct))
    /// </code>
    /// </summary>
    /// <param name="confirm">The other device's name for itself, the six digits, and the token</param>
    public HubPairingBuilder Confirm(Func<string, string, CancellationToken, Task<bool>> confirm)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        this.Settings.Confirm = confirm;
        return this;
    }

    /// <summary>
    /// What this device calls itself to the one it pairs with. Default: the name it connects or hosts with.
    /// </summary>
    public HubPairingBuilder DeviceName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        this.Settings.DeviceName = name;
        return this;
    }

    /// <summary>
    /// How long both people get to compare the codes. Default: 2 minutes.
    /// </summary>
    public HubPairingBuilder Timeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        this.Settings.Timeout = timeout;
        return this;
    }

    internal static HubPairingSettings Build(Action<HubPairingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException("A browser can't pair: .NET has no key exchange or AES-GCM there. Use https.");

        var builder = new HubPairingBuilder();
        configure(builder);
        if (builder.Settings.Confirm == null)
            throw new InvalidOperationException("Pairing needs Confirm(...): someone has to compare the codes");
        return builder.Settings;
    }
}


internal sealed class HubPairingSettings
{
    public Func<string, string, CancellationToken, Task<bool>>? Confirm { get; set; }
    public string? DeviceName { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// One question at a time: a stranger can't stack them up, and nobody compares the wrong code
    /// </summary>
    public SemaphoreSlim Asking { get; } = new(1, 1);
}


/// <summary>
/// One side of pairing: how it asks, and who it knows
/// </summary>
internal sealed record HubPairingSide(HubPairingSettings Settings, HubPairings Pairings);
