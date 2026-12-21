using System.Text.Json.Serialization;
using Shiny.UniversalHubs;

namespace Sample.Hub;

/// <summary>
/// A members' club: only paired devices get in, and what someone may do there depends on who they are signed in as. Everyone
/// can see what each of the hub's guards does.
/// </summary>
[UniversalHubContract]
public interface IClubHub
{
    /// <summary>
    /// Who the host takes this device for
    /// </summary>
    Task<string> WhoAmI();

    /// <summary>
    /// Anyone in the club
    /// </summary>
    Task<int> Count();

    /// <summary>
    /// Members and admins
    /// </summary>
    Task Reset();

    /// <summary>
    /// Admins
    /// </summary>
    Task Announce(string text);

    /// <summary>
    /// Takes half a second - the hub runs two at once for each client, lets two wait and refuses the rest
    /// </summary>
    Task Slow();

    /// <summary>
    /// Client to host: counted as it arrives, and never faster than the host takes it. Returns how many bytes came.
    /// </summary>
    Task<long> Upload(IAsyncEnumerable<byte[]> chunks);

    /// <summary>
    /// The length of the text, which was smaller on its way: calls over 1 KB are compressed
    /// </summary>
    Task<int> Measure(string text);

    /// <summary>
    /// How many bytes the club has received so far, from everyone
    /// </summary>
    Task<long> Received();

    event Action<int> Counted;
    event Action<string> Announced;
}


[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(byte[]))]
public partial class ClubJsonContext : JsonSerializerContext;
