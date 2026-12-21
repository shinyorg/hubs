using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.UniversalHubs;
using Sample.Hub;

namespace Sample.Services;

/// <summary>
/// The club's registration, the same for the phone and the Mac app
/// </summary>
public static class ClubSetup
{
    public const string HubName = "club";
    public const string CharacteristicUuid = "37625852-7287-4de0-92f8-0b8a25e755ec";
    public const string MdnsServiceType = "_uniclub._tcp";


    public static UniversalServerBuilder AddClub(this UniversalServerBuilder server, string bleServiceUuid) => server
        // both people compare a six digit code, once - from then on everything between the two devices is encrypted
        .Pairing(p => p.Confirm(PairingPrompt.Ask))
        // whose token it is - the chat and the game never send one, so nothing changes for them
        .Authenticate((token, _) => Task.FromResult<HubSignIn?>(DemoAccounts.Validate(token)))
        .Authorize((call, permission, _) => ValueTask.FromResult(
            permission == ClubHub.ResetPermission && call.User is { } user && DemoAccounts.Roles.Any(user.IsInRole)
        ))
        .AddHub<ClubHub>(HubName, hub =>
        {
            hub
                .RequirePairing()
                .MaxConcurrentCalls(2, waiting: 2)
                .Filter(sp => new ClubLog(sp.GetRequiredService<ClubHost>()))
                .UseHttp(MdnsServiceType).Compress<HttpHostTransport>()
                .UseMultipeer().Compress<MultipeerHostTransport>()
                .UseBluetoothLE(bleServiceUuid, CharacteristicUuid).Compress<BleHostTransport>();
#if ANDROID
            hub.UseNearby().Compress<NearbyHostTransport>();
#endif
        });


    /// <param name="alsoOver">Transports only some platforms have</param>
    public static IServiceCollection AddClubClient(this IServiceCollection services, string bleServiceUuid, string multipeerServiceType, Action<UniversalHubClientOptions>? alsoOver = null)
    {
        Json.AddContext(ClubJsonContext.Default);
#if MACOS
        services.AddSingleton<IHubKeyStore>(_ => new HubKeyFiles(Path.Combine(FileSystem.AppDataDirectory, "keys")));
#else
        services.AddSingleton<IHubKeyStore, SecureKeys>();
#endif
        return services.AddUniversalHubClient<IClubHub>(HubName, o =>
        {
            o
                .Pairing(p => p.Confirm(PairingPrompt.Ask))
                // asked for at every connect. It only goes over an encrypted link, which pairing makes of any transport.
                .AccessToken(_ => Task.FromResult(DemoAccounts.CreateToken(ClubRole.Current, PlayerSettings.CurrentName)))
                .UseHttp(MdnsServiceType)
                .UseMultipeer(multipeerServiceType);
            alsoOver?.Invoke(o);
            o.UseBluetoothLE(bleServiceUuid, CharacteristicUuid);
        });
    }
}


/// <summary>
/// Who this device signs in as when it visits a club
/// </summary>
public static class ClubRole
{
    public static string Current { get; set; } = DemoAccounts.Guest;
}


#if !MACOS
/// <summary>
/// This device's private key, in the Keychain or behind the Keystore
/// </summary>
public class SecureKeys : IHubKeyStore
{
    public async ValueTask<byte[]?> Load(string name, CancellationToken cancellationToken)
        => await SecureStorage.Default.GetAsync(name) is { } value ? Convert.FromBase64String(value) : null;

    public async ValueTask Save(string name, byte[] value, CancellationToken cancellationToken)
        => await SecureStorage.Default.SetAsync(name, Convert.ToBase64String(value));
}
#endif


/// <summary>
/// The question both people answer, whatever page they are on
/// </summary>
public static class PairingPrompt
{
    public static async Task<bool> Ask(string device, string code, CancellationToken cancellationToken)
    {
        var services = IPlatformApplication.Current!.Services;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.GetRequiredService<IPlatform>().InvokeOnMainThread(async () =>
        {
            try
            {
                var same = await services.GetRequiredService<IDialogs>().Confirm(
                    $"Pair with {device}?",
                    $"Does it show the same code?\n\n{code[..3]} {code[3..]}",
                    "Same code",
                    "No"
                );
                answer.TrySetResult(same);
            }
            catch (Exception ex)
            {
                answer.TrySetException(ex);
            }
        });
        // cancelled when the other person said no, or nobody answered in time. This dialog can't be closed from code: it stays
        // up, and its answer no longer counts.
        return await answer.Task.WaitAsync(cancellationToken);
    }
}
