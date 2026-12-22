using Shiny.UniversalHubs;
using Sample.Services;

namespace Sample.Hub;

/// <summary>
/// [HubRequires] says who may call a method. It is on the hub, not on the contract: clients have the contract too.
/// </summary>
public class ClubHub(ClubHost club, IUniversalHubHost host) : UniversalHub<IClubHub>
{
    public const string ResetPermission = "club.reset";


    public Task<string> WhoAmI()
    {
        // the signed in user, or else the paired device
        var user = this.Context.User!;
        var role = DemoAccounts.Roles.FirstOrDefault(user.IsInRole) ?? DemoAccounts.Guest;

        // the same phone with the chat or a game open here too: over Bluetooth or Nearby, where one link carries them all (the chat
        // and the game don't pair, so over Wi-Fi or Multipeer nothing ties them to this device)
        var others = host.ConnectionsOf(this.Context.Device).Select(x => x.Hub).Where(x => x != ClubSetup.HubName).Distinct().ToList();
        var also = others.Count == 0 ? "" : $", also in {String.Join(" and ", others)}";
        return Task.FromResult($"{user.Identity?.Name} ({role}{also})");
    }


    public async Task<int> Count()
    {
        var count = club.Add();
        await this.Clients.All.Counted(count);
        return count;
    }


    [HubRequires(ResetPermission)]   // a permission: ClubSetup's Authorize decides
    public Task Reset()
    {
        club.Clear();
        return this.Clients.All.Counted(0);
    }


    [HubRequires(Role = DemoAccounts.Admin)]   // a role of the signed in user: needs no code
    public Task Announce(string text)
    {
        // an argument is only what the client sent, whoever they are
        if (String.IsNullOrWhiteSpace(text) || text.Length > 100)
            throw new HubException("Say something short");

        return this.Clients.All.Announced(text.Trim());
    }


    public Task Slow() => Task.Delay(500, this.Context.ConnectionAborted);


    public async Task<long> Upload(IAsyncEnumerable<byte[]> chunks)
    {
        long total = 0;
        await foreach (var chunk in chunks)
            total += chunk.Length;
        return total;
    }


    public Task<int> Measure(string text) => Task.FromResult(text.Length);

    public Task<long> Received() => Task.FromResult(club.BytesIn);
}
