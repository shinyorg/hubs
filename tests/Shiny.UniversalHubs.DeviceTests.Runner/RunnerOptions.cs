using System.Text.Json;

namespace Shiny.UniversalHubs.DeviceTests.Runner;

/// <summary>
/// What to run. With no narrowing flags it is the full matrix - every pair of the three devices, every transport they
/// share, both directions. Device identities come from flags, then UHT_* environment variables, then
/// tests/devices.local.json (git-ignored).
/// </summary>
public sealed class RunnerOptions
{
    public static readonly string[] AllPlatforms = [Platforms.Ios, Platforms.Android, Platforms.MacOS];

    public string[] Devices { get; private set; } = AllPlatforms;
    public string[]? Pairs { get; private set; }
    public string[]? Transports { get; private set; }
    public string? Filter { get; private set; }
    public double Patience { get; private set; }

    public string? IosUdid { get; private set; }
    public string? IosAgent { get; private set; }
    public string? AndroidSerial { get; private set; }
    public string? AndroidAgent { get; private set; }
    public string? MacCodesignKey { get; private set; }

    public bool Build { get; private set; } = true;
    public bool Launch { get; private set; } = true;
    public List<string> BuildArgs { get; } = new();
    public string? JUnitPath { get; private set; }
    public bool List { get; private set; }
    public bool Verbose { get; private set; }
    public string RepoRoot { get; private set; } = FindRepoRoot();
    public string LogDirectory => this.logDirectory ?? Path.Combine(this.RepoRoot, "artifacts", "device-tests", "logs");
    string? logDirectory;

    /// <summary>True when any flag cut the matrix down - recorded in the JUnit so a partial run can't pass for a full one</summary>
    public bool IsNarrowed => this.Devices.Length < AllPlatforms.Length || this.Pairs != null || this.Transports != null || this.Filter != null;


    public static RunnerOptions Parse(string[] args)
    {
        var o = new RunnerOptions();
        o.LoadLocalConfig();
        o.IosUdid = Environment.GetEnvironmentVariable("UHT_IOS_UDID") ?? o.IosUdid;
        o.IosAgent = Environment.GetEnvironmentVariable("UHT_IOS_AGENT") ?? o.IosAgent;
        o.AndroidSerial = Environment.GetEnvironmentVariable("UHT_ANDROID_SERIAL") ?? o.AndroidSerial;

        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            string[] List() => Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            switch (args[i])
            {
                case "--devices": o.Devices = List(); break;
                case "--pairs": o.Pairs = List(); break;
                case "--transports": o.Transports = List(); break;
                case "--filter": o.Filter = Next(); break;
                case "--patience": o.Patience = Double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--ios-udid": o.IosUdid = Next(); break;
                case "--ios-agent": o.IosAgent = Next(); break;
                case "--android-serial": o.AndroidSerial = Next(); break;
                case "--android-agent": o.AndroidAgent = Next(); break;
                case "--mac-codesign-key": o.MacCodesignKey = Next(); break;
                case "--no-build": o.Build = false; break;
                case "--no-launch": o.Launch = false; o.Build = false; break;
                case "--build-arg": o.BuildArgs.Add(Next()); break;
                case "--junit": o.JUnitPath = Next(); break;
                case "--logs": o.logDirectory = Path.GetFullPath(Next()); break;
                case "--list": o.List = true; break;
                case "-v":
                case "--verbose": o.Verbose = true; break;
                case "-h":
                case "--help": throw new HelpRequestedException();
                default: throw new ArgumentException($"Unknown option {args[i]} - see --help");
            }
        }

        foreach (var d in o.Devices.Where(d => !AllPlatforms.Contains(d)))
            throw new ArgumentException($"Unknown device '{d}' - use {String.Join(", ", AllPlatforms)}");
        foreach (var t in (o.Transports ?? []).Where(t => !TransportNames.All.Contains(t)))
            throw new ArgumentException($"Unknown transport '{t}' - use {String.Join(", ", TransportNames.All)}");

        return o;
    }


    void LoadLocalConfig()
    {
        var path = Path.Combine(this.RepoRoot, "tests", "devices.local.json");
        if (!File.Exists(path))
            return;

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        string? Read(string device, string key)
            => doc.RootElement.TryGetProperty(device, out var d) && d.TryGetProperty(key, out var v) ? v.GetString() : null;

        this.IosUdid = Read("ios", "udid");
        this.IosAgent = Read("ios", "agent");
        this.AndroidSerial = Read("android", "serial");
        this.AndroidAgent = Read("android", "agent");
        this.MacCodesignKey = Read("macos", "codesignKey");
    }


    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Hubs.slnx")))
            dir = dir.Parent;

        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }


    public const string Help = """
        Shiny.UniversalHubs device tests - runs the scenario matrix over real radios.

        With no narrowing flags it runs the FULL matrix: iPhone, Android phone and Mac, every pair, every transport the
        pair shares, both directions. A device the matrix needs that isn't attached fails the run (exit 2) - it is never
        skipped.

        Narrowing (recorded in the JUnit output):
          --devices ios,android,macos      the devices in the matrix (default: all three)
          --pairs ios-macos,android-macos  only these pairs
          --transports Http,Multipeer      only these transports (BluetoothLE, Http, Multipeer, Nearby)
          --filter Files,Calls.Echo        only scenarios starting with these (Area or Area.Check)

        Devices (flags, then UHT_IOS_UDID / UHT_IOS_AGENT / UHT_ANDROID_SERIAL, then tests/devices.local.json):
          --ios-udid <udid>                default: the one connected physical iPhone
          --ios-agent <url>                default: forwarded through usbmuxd to 127.0.0.1:9311
          --android-serial <serial>        default: the one attached Android phone
          --android-agent <url>            default: adb forward to 127.0.0.1:9313
          --mac-codesign-key <identity>    default: this Mac's Developer ID Application / Apple Development identity

        Running:
          --no-build                       install and launch what is already built
          --no-launch                      use the apps already running (implies --no-build)
          --build-arg <arg>                passed to every dotnet build (repeat), eg. -p:ShinyVersion=7.2.1-local.1
          --patience <n>                   scale every timeout (default: 1, 4 for Bluetooth)
          --junit <path>                   write JUnit XML
          --logs <dir>                     each app's log for the run (default: artifacts/device-tests/logs)
          --list                           print the matrix cells and exit
          -v, --verbose                    print every command
        """;
}


public sealed class HelpRequestedException : Exception;


public static class Platforms
{
    public const string Ios = "ios";
    public const string Android = "android";
    public const string MacOS = "macos";
}
