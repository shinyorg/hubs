using System.Text.Json.Serialization;

namespace Shiny.UniversalHubs.Browser;

/// <summary>
/// The hub the browser check talks to - linked into Shiny.UniversalHubs.Browser.Host, which serves it
/// </summary>
[UniversalHubContract]
public interface IBrowserHub
{
    Task<string> Echo(string text);
    Task<string?> Device();

    /// <summary>
    /// The host revokes this client's device - closing every connection carrying it - shortly after answering
    /// </summary>
    Task RevokeMe();

    event Action<string> Said;
}


public static class BrowserHubInfo
{
    public const string HubName = "browser";
    public const string Token = "browser-token";
}


[JsonSerializable(typeof(string))]
public partial class BrowserJsonContext : JsonSerializerContext;
