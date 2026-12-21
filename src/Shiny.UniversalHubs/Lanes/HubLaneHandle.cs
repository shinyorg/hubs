using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiny.UniversalHubs;

/// <summary>
/// What travels in the place of a file, media or stream argument: the lane it is on, and what there is to know about it
/// </summary>
/// <param name="Lane">The lane's number</param>
/// <param name="Name">A file's name</param>
/// <param name="Length">A file's size, when known</param>
/// <param name="ContentType">A file's media type</param>
/// <param name="Properties">What the app said about a file</param>
/// <param name="Resumable">The sender can go back in a file, so a dropped link doesn't end it</param>
/// <param name="MaxPacketSize">The largest media packet its opener takes</param>
/// <param name="Credit">For media: how much its opener takes from the start - a credit message would arrive before the handle</param>
/// <param name="Reliable">Media that waits rather than drops</param>
internal sealed record HubLaneHandle(
    uint Lane,
    string? Name = null,
    long? Length = null,
    string? ContentType = null,
    IReadOnlyDictionary<string, string>? Properties = null,
    bool Resumable = false,
    int? MaxPacketSize = null,
    long Credit = 0,
    bool Reliable = false
)
{
    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, HubLaneJsonContext.Default.HubLaneHandle);


    /// <summary>
    /// The handle an argument holds - null for a null argument
    /// </summary>
    public static HubLaneHandle? Read(ReadOnlyMemory<byte> value)
    {
        if (value.IsEmpty)
            return null;

        try
        {
            return JsonSerializer.Deserialize(value.Span, HubLaneJsonContext.Default.HubLaneHandle);
        }
        catch (JsonException ex)
        {
            throw new HubProtocolException($"Unreadable file, media or stream argument: {ex.Message}");
        }
    }
}


[JsonSerializable(typeof(HubLaneHandle))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
internal partial class HubLaneJsonContext : JsonSerializerContext;
