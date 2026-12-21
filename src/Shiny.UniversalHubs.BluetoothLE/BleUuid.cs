using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Shiny.UniversalHubs;

internal static class BleUuid
{
    // 0000xxxx-0000-1000-8000-00805F9B34FB - the Bluetooth base UUID short forms expand into
    const string BaseSuffix = "-0000-1000-8000-00805f9b34fb";


    /// <summary>
    /// Validates a UUID and gives its full 128-bit form - Android only takes those. 16-bit (<c>180F</c>) and 32-bit
    /// (<c>0000180F</c>) forms expand onto the Bluetooth base UUID; they advertise in 2 and 4 bytes instead of 16. Short
    /// UUIDs the Bluetooth SIG hasn't assigned to you work, but aren't compliant.
    /// </summary>
    public static string Normalize(string uuid, string paramName)
    {
        var trimmed = uuid?.Trim() ?? String.Empty;
        if (trimmed.Length is 4 or 8 && UInt32.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var shortForm))
            return shortForm.ToString("x8", CultureInfo.InvariantCulture) + BaseSuffix;

        if (!Guid.TryParse(trimmed, out var guid))
            throw new ArgumentException($"'{uuid}' must be a 128-bit UUID, or a 16-bit or 32-bit one (eg. 180F)", paramName);

        return guid.ToString();
    }


    static readonly Guid nameSpace = new("6f1d3c52-8a0e-4c1b-9d57-2e4b7a90c6f3");

    /// <summary>
    /// The UUID a name always has (RFC 9562, version 5). Deployed devices find each other by it, so it can't change.
    /// </summary>
    public static string FromName(string name)
    {
        var id = SHA1.HashData([.. nameSpace.ToByteArray(bigEndian: true), .. Encoding.UTF8.GetBytes(name)]).AsSpan(0, 16);
        id[6] = (byte)((id[6] & 0x0F) | 0x50);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true).ToString();
    }


    /// <summary>
    /// How many bytes a (normalized) UUID takes in an advertisement: 2 for a 16-bit one, 4 for 32-bit, 16 otherwise
    /// </summary>
    public static int AdvertisedSize(string normalized)
    {
        if (!normalized.EndsWith(BaseSuffix, StringComparison.OrdinalIgnoreCase))
            return 16;

        return normalized.StartsWith("0000", StringComparison.Ordinal) ? 2 : 4;
    }
}


/// <summary>
/// What fits in a BLE advertisement: 31 bytes, 3 of them the flags, and each size of service UUID in a field of its own
/// (2 bytes of header plus the UUIDs). One 128-bit UUID fits beside a short name; two don't fit at all.
/// </summary>
internal static class BleAdvertisement
{
    public const int MaxLength = 31;
    const int FlagsLength = 3;
    const int FieldHeaderLength = 2;


    /// <summary>
    /// The bytes the service UUIDs of <paramref name="hubs"/> set up to be advertised take, with the flags
    /// </summary>
    public static int Length(IEnumerable<BleHubSettings> hubs)
    {
        var sizes = hubs
            .Where(x => x.Advertise)
            .Select(x => x.ServiceUuid)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(BleUuid.AdvertisedSize);

        return FlagsLength + sizes.Sum(g => FieldHeaderLength + g.Key * g.Count());
    }


    /// <summary>
    /// The local name, shortened (on a UTF-8 boundary) to the room <paramref name="serviceUuids"/> leave in the
    /// advertisement - null when there is none. For macOS, which puts the name in the advertisement itself rather than
    /// the scan response: a name that doesn't fit there pushes the service UUIDs out, and nothing scanning for them sees
    /// the host.
    /// </summary>
    public static string? FitName(string? name, IReadOnlyCollection<string> serviceUuids)
    {
        if (String.IsNullOrEmpty(name))
            return name;

        var used = FlagsLength + serviceUuids
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(BleUuid.AdvertisedSize)
            .Sum(g => FieldHeaderLength + g.Key * g.Count());
        var room = MaxLength - used - FieldHeaderLength;
        if (room <= 0)
            return null;

        var bytes = System.Text.Encoding.UTF8.GetBytes(name);
        if (bytes.Length <= room)
            return name;

        // back off to the start of a character - never half of one
        var cut = room;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
            cut--;

        return cut == 0 ? null : System.Text.Encoding.UTF8.GetString(bytes, 0, cut);
    }


    /// <summary>
    /// Throws when every advertised hub's service, running or not, wouldn't fit in one advertisement
    /// </summary>
    public static void Check(IEnumerable<BleHubSettings> hubs)
    {
        var list = hubs.ToList();
        var length = Length(list);
        if (length > MaxLength)
        {
            var uuids = String.Join(", ", list.Where(x => x.Advertise).Select(x => x.ServiceUuid).Distinct(StringComparer.OrdinalIgnoreCase));
            throw new InvalidOperationException(
                $"The advertised BLE services ({uuids}) need {length} bytes and an advertisement holds {MaxLength} - use 16-bit or 32-bit " +
                "service UUIDs, share a service between hubs, or set advertise: false on hubs found another way"
            );
        }
    }
}
