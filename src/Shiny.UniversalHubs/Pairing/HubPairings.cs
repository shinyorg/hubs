using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

internal sealed record StoredPairing(string Key, string Name, DateTimeOffset PairedAt);

[JsonSerializable(typeof(List<StoredPairing>))]
internal partial class PairingJsonContext : JsonSerializerContext;


/// <summary>
/// This device's key and the devices it knows, for every hub the app hosts and uses
/// </summary>
internal sealed class HubPairings(IHubKeyStore? store, ILogger? logger) : IHubPairings
{
    internal const string IdentityName = "shiny-hub-identity";
    internal const string DevicesName = "shiny-hub-paired";

    readonly SemaphoreSlim gate = new(1, 1);
    readonly ConcurrentDictionary<object, (string Id, Action End)> links = new();
    volatile State? state;

    sealed record State(byte[] PrivateKey, string Id, IReadOnlyList<StoredPairing> Devices);


    public static string IdOf(ReadOnlySpan<byte> publicKey) => Convert.ToHexStringLower(SHA256.HashData(publicKey))[..32];

    static PairedDevice ToDevice(StoredPairing x) => new(IdOf(Convert.FromBase64String(x.Key)), x.Name, x.PairedAt);


    public async Task<string> GetId(CancellationToken cancellationToken = default)
        => (await this.Load(cancellationToken).ConfigureAwait(false)).Id;


    public async Task<IReadOnlyList<PairedDevice>> GetAll(CancellationToken cancellationToken = default)
        => (await this.Load(cancellationToken).ConfigureAwait(false)).Devices.Select(ToDevice).ToList();


    /// <summary>
    /// This device's key, for the caller to dispose - one each, since a key isn't for several threads
    /// </summary>
    public async Task<ECDiffieHellman> GetIdentity(CancellationToken cancellationToken)
    {
        var loaded = await this.Load(cancellationToken).ConfigureAwait(false);
        var key = ECDiffieHellman.Create();
        key.ImportECPrivateKey(loaded.PrivateKey, out _);
        return key;
    }


    public async Task<PairedDevice?> Find(byte[] publicKey, CancellationToken cancellationToken)
    {
        var key = Convert.ToBase64String(publicKey);
        var found = (await this.Load(cancellationToken).ConfigureAwait(false)).Devices.FirstOrDefault(x => x.Key == key);
        return found == null ? null : ToDevice(found);
    }


    public async Task<PairedDevice> Add(byte[] publicKey, string name, CancellationToken cancellationToken)
    {
        var added = new StoredPairing(Convert.ToBase64String(publicKey), name, DateTimeOffset.UtcNow);
        await this.Change(x => [.. x.Where(y => y.Key != added.Key), added], cancellationToken).ConfigureAwait(false);
        var device = ToDevice(added);
        logger?.LogInformation("Paired with {Device} ({Id})", device.Name, device.Id);
        return device;
    }


    public async Task<bool> Forget(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var known = false;
        await this.Change(
            x =>
            {
                known = x.Any(y => ToDevice(y).Id == id);
                return x.Where(y => ToDevice(y).Id != id).ToList();
            },
            cancellationToken
        ).ConfigureAwait(false);

        foreach (var link in this.links.Values.Where(x => x.Id == id))
        {
            try
            {
                link.End();
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not disconnect {Id}", id);
            }
        }
        return known;
    }


    /// <summary>
    /// Has <paramref name="end"/> run when the device is forgotten, until <see cref="Untrack"/>
    /// </summary>
    /// <returns>False when it was forgotten already</returns>
    public bool Track(object link, string id, Action end)
    {
        this.links[link] = (id, end);
        // looked at after it is listed, so a Forget that runs now is seen here or sees the link
        return this.state?.Devices.Any(x => ToDevice(x).Id == id) == true;
    }

    public void Untrack(object link) => this.links.TryRemove(link, out _);


    async Task Change(Func<IReadOnlyList<StoredPairing>, List<StoredPairing>> change, CancellationToken cancellationToken)
    {
        var loaded = await this.Load(cancellationToken).ConfigureAwait(false);
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            loaded = this.state ?? loaded;
            var devices = change(loaded.Devices);
            await this.Store.Save(DevicesName, JsonSerializer.SerializeToUtf8Bytes(devices, PairingJsonContext.Default.ListStoredPairing), cancellationToken).ConfigureAwait(false);
            this.state = loaded with { Devices = devices };
        }
        finally
        {
            this.gate.Release();
        }
    }


    IHubKeyStore Store => store ?? throw new InvalidOperationException(
        "Pairing needs somewhere to keep this device's key: add an IHubKeyStore to the container - over the platform's secure storage, or services.AddSingleton<IHubKeyStore>(new HubKeyFiles(folder))"
    );


    async Task<State> Load(CancellationToken cancellationToken)
    {
        if (this.state is { } ready)
            return ready;

        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.state is { } loaded)
                return loaded;

            // a key that is there and can't be read is an error, not a reason to become a new device
            using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var stored = await this.Store.Load(IdentityName, cancellationToken).ConfigureAwait(false);
            if (stored == null)
            {
                stored = key.ExportECPrivateKey();
                await this.Store.Save(IdentityName, stored, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                key.ImportECPrivateKey(stored, out _);
                if (key.KeySize != 256)
                    throw new CryptographicException("This device's stored key isn't a P-256 key");
            }

            var devices = await this.Store.Load(DevicesName, cancellationToken).ConfigureAwait(false) is { Length: > 0 } json
                ? JsonSerializer.Deserialize(json, PairingJsonContext.Default.ListStoredPairing) ?? []
                : [];
            return this.state = new State(stored, IdOf(NoiseHandshake.Export(key)), devices);
        }
        finally
        {
            this.gate.Release();
        }
    }
}
