using System.Text.Json;

namespace Shiny.UniversalHubs.DeviceTests.Runner;

/// <summary>
/// One device in the matrix and the host-side controls for it: is it there (preflight), build, install, launch, and
/// where its DevFlow agent listens
/// </summary>
public sealed class TargetDevice(string platform, RunnerOptions options)
{
    public string Platform => platform;
    public string? Id { get; private set; }
    public string? AgentUrl { get; private set; }

    public override string ToString() => this.Id == null ? platform : $"{platform} {this.Id}";

    string Project => Path.Combine(
        options.RepoRoot,
        "tests",
        platform == Platforms.MacOS ? "Shiny.UniversalHubs.DeviceTests.MacOS" : "Shiny.UniversalHubs.DeviceTests"
    );


    // ---- preflight ----

    /// <summary>
    /// Null when the device is attached and usable, otherwise why not
    /// </summary>
    public async Task<string?> Preflight(CancellationToken ct) => platform switch
    {
        Platforms.Ios => await this.PreflightIos(ct),
        Platforms.Android => await this.PreflightAndroid(ct),
        _ => await this.PreflightMac(ct)
    };


    sealed record Phone(string? Udid, string? Name, bool Connected, bool DeveloperMode);


    async Task<string?> PreflightIos(CancellationToken ct)
    {
        var phones = await ListPhones(ct);
        if (phones == null)
            return "xcrun devicectl failed - is Xcode installed?";

        // an idle phone's tunnel reads "disconnected" until something talks to it - wake the candidates before calling
        // one missing (a phone that really isn't there just times out)
        var asleep = phones.Where(x => !x.Connected && x.Udid != null && (options.IosUdid == null || x.Udid == options.IosUdid)).ToList();
        if (asleep.Count > 0)
        {
            await Task.WhenAll(asleep.Select(x => Wake(x.Udid!, ct)));
            phones = await ListPhones(ct) ?? phones;
        }

        var connectedPhones = phones.Where(x => x.Connected).ToList();
        var phone = options.IosUdid == null
            ? (connectedPhones.Count == 1 ? connectedPhones[0] : null)
            : phones.FirstOrDefault(x => x.Udid == options.IosUdid);

        if (phone == null)
        {
            var connected = phones.Count(x => x.Connected);
            return options.IosUdid != null
                ? $"the iPhone {options.IosUdid} isn't paired with this Mac"
                : connected == 0
                    ? "no physical iPhone is connected (xcrun devicectl list devices)" + (phones.Count == 0 ? "" : $" - paired but not connected: {String.Join(", ", phones.Select(x => x.Name))}; plug one in and unlock it")
                    : $"{connected} iPhones are connected - pick one with --ios-udid";
        }
        if (!phone.Connected)
            return $"the iPhone {phone.Name} is paired but not connected - plug it in or unlock it";
        if (!phone.DeveloperMode)
            return $"Developer Mode is off on {phone.Name} (Settings > Privacy & Security > Developer Mode)";
        if (await IsLocked(phone.Udid!, ct))
            return $"{phone.Name} is locked - unlock it (the app keeps the screen on once it is running)";

        this.Id = phone.Udid;
        this.AgentUrl = options.IosAgent;
        return null;
    }


    static async Task<List<Phone>?> ListPhones(CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"uht-devices-{Guid.NewGuid():N}.json");
        var result = await Shell.Run("xcrun", ["devicectl", "list", "devices", "--json-output", file], ct);
        if (!result.Success)
            return null;

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct));
        File.Delete(file);

        return doc.RootElement.GetProperty("result").GetProperty("devices").EnumerateArray()
            .Where(x => Str(x, "hardwareProperties", "reality") == "physical" && Str(x, "hardwareProperties", "deviceType") == "iPhone")
            .Select(x => new Phone(
                Str(x, "hardwareProperties", "udid"),
                Str(x, "deviceProperties", "name"),
                Str(x, "connectionProperties", "tunnelState") == "connected",
                Str(x, "deviceProperties", "developerModeStatus") == "enabled"
            ))
            .ToList();
    }


    // a locked phone suspends the app it launches: its agent and its host go quiet
    static async Task<bool> IsLocked(string udid, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"uht-lock-{Guid.NewGuid():N}.json");
        var result = await Shell.Run("xcrun", ["devicectl", "device", "info", "lockState", "--device", udid, "--json-output", file], ct);
        if (!result.Success || !File.Exists(file))
            return false;

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct));
        File.Delete(file);
        return doc.RootElement.TryGetProperty("result", out var r)
            && r.TryGetProperty("passcodeRequired", out var locked)
            && locked.ValueKind == JsonValueKind.True;
    }


    static async Task Wake(string udid, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await Shell.Run("xcrun", ["devicectl", "device", "info", "details", "--device", udid], cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
    }


    async Task<string?> PreflightAndroid(CancellationToken ct)
    {
        var devices = await Shell.Run(Shell.Adb, ["devices"], ct);
        if (!devices.Success)
            return $"adb isn't available ({Shell.Adb}) - install Android platform-tools or set ANDROID_HOME";

        var attached = devices.StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1)
            .Select(x => x.Split('\t'))
            .Where(x => x.Length == 2 && x[1] == "device")
            .Select(x => x[0])
            .Where(x => !x.StartsWith("emulator-", StringComparison.Ordinal))   // Bluetooth and Nearby need a real phone
            .ToList();

        var serial = options.AndroidSerial ?? (attached.Count == 1 ? attached[0] : null);
        if (serial == null)
        {
            return attached.Count == 0
                ? "no physical Android phone is attached (adb devices) - plug one in with USB debugging on"
                : $"{attached.Count} Android phones are attached - pick one with --android-serial";
        }
        if (!attached.Contains(serial))
            return $"the Android phone {serial} isn't attached (adb devices)";

        var gms = await Shell.Run(Shell.Adb, ["-s", serial, "shell", "pm", "path", "com.google.android.gms"], ct);
        if (!gms.Success || String.IsNullOrWhiteSpace(gms.StdOut))
            return $"{serial} has no Google Play services - Nearby needs them";

        this.Id = serial;
        this.AgentUrl = options.AndroidAgent ?? $"http://127.0.0.1:{DeviceTestConstants.AndroidAgentPort}";
        return null;
    }


    async Task<string?> PreflightMac(CancellationToken ct)
    {
        var result = await Shell.Run("system_profiler", ["SPBluetoothDataType", "-json"], ct);
        if (result.Success && result.StdOut.Contains("\"controller_state\" : \"attrib_off\"", StringComparison.Ordinal))
            return "Bluetooth is off on this Mac";

        this.AgentUrl = $"http://127.0.0.1:{DeviceTestConstants.MacOSAgentPort}";

        // macOS ties an ad-hoc signed app's Bluetooth and Local Network permission to the binary's hash, so every rebuild
        // asks again - and an unanswered prompt leaves Bluetooth hosting and scanning waiting. Signed with a real identity
        // the permission sticks to the developer team and survives rebuilds.
        this.codesignKey = options.MacCodesignKey ?? await FindSigningIdentity(ct);
        if (this.codesignKey == null)
            return "no code signing identity on this Mac - an ad-hoc signed app asks for Bluetooth again after every build (pass --mac-codesign-key)";

        return null;
    }


    string? codesignKey;

    static async Task<string?> FindSigningIdentity(CancellationToken ct)
    {
        var result = await Shell.Run("security", ["find-identity", "-v", "-p", "codesigning"], ct);
        if (!result.Success)
            return null;

        // eg.   3) 8A9D6A...  "Developer ID Application: Someone (TEAMID)"
        var names = result.StdOut
            .Split('\n')
            .Select(x => x.IndexOf('"') is var start and >= 0 && x.LastIndexOf('"') is var end && end > start ? x[(start + 1)..end] : null)
            .Where(x => x != null)
            .ToList();

        return names.FirstOrDefault(x => x!.StartsWith("Developer ID Application:", StringComparison.Ordinal))
            ?? names.FirstOrDefault(x => x!.StartsWith("Apple Development:", StringComparison.Ordinal));
    }


    // ---- build, install, launch ----

    public async Task Build(CancellationToken ct)
    {
        List<string> args = platform switch
        {
            Platforms.Ios => ["build", this.Project, "-f", "net11.0-ios", "-c", "Debug", "-r", "ios-arm64"],
            // a Debug APK leaves its assemblies out for Fast Deployment (pushed by -t:Install) - installed with adb it can't
            // start ("Failed to load System.Private.CoreLib.dll"), so the runner's build embeds them
            Platforms.Android => ["build", this.Project, "-f", "net11.0-android", "-c", "Debug", "-p:EmbedAssembliesIntoApk=true"],
            // the macOS head links the shared files - an incremental build can miss edits to them
            _ => ["build", this.Project, "-c", "Debug", "--no-incremental", $"-p:CodesignKey={this.codesignKey}"]
        };
        args.AddRange(options.BuildArgs);
        await Shell.RunChecked("dotnet", args, ct);
    }


    public async Task InstallAndLaunch(CancellationToken ct)
    {
        switch (platform)
        {
            case Platforms.Ios:
                await Shell.RunChecked("xcrun", ["devicectl", "device", "install", "app", "--device", this.Id!, this.Output("net11.0-ios/ios-arm64", "*.app")], ct);
                // a plain launch - attached to devicectl's console the app couldn't be seen over Bluetooth, or scan
                await Shell.RunChecked("xcrun", ["devicectl", "device", "process", "launch", "--terminate-existing", "--device", this.Id!, DeviceTestConstants.AppId], ct);
                break;

            case Platforms.Android:
                await Shell.RunChecked(Shell.Adb, ["-s", this.Id!, "install", "-r", this.Output("net11.0-android", "*-Signed.apk")], ct);
                await this.GrantAndroidPermissions(ct);
                await Shell.Run(Shell.Adb, ["-s", this.Id!, "shell", "am", "force-stop", DeviceTestConstants.AppId], ct);
                await Shell.Run(Shell.Adb, ["-s", this.Id!, "logcat", "-c"], ct);
                this.logging = Shell.StartLogging(Shell.Adb, ["-s", this.Id!, "logcat", "-v", "time"], this.LogFile);
                await Shell.RunChecked(Shell.Adb, ["-s", this.Id!, "shell", "monkey", "-p", DeviceTestConstants.AppId, "-c", "android.intent.category.LAUNCHER", "1"], ct);
                break;

            default:
                await Shell.Run("pkill", ["-f", "Contents/MacOS/Shiny.UniversalHubs.DeviceTests.MacOS"], ct);
                Directory.CreateDirectory(options.LogDirectory);
                File.Delete(this.LogFile);   // open appends - one run per log
                await Shell.RunChecked("open", ["-n", "--stdout", this.LogFile, "--stderr", this.LogFile, this.Output("net11.0-macos/osx-arm64", "*.app")], ct);
                break;
        }
    }


    /// <summary>
    /// The agent on an Android phone is reached through adb's port forward; it has to be in place before the first call
    /// </summary>
    public async Task ForwardAgent(CancellationToken ct)
    {
        if (platform == Platforms.Android && options.AndroidAgent == null)
        {
            var port = DeviceTestConstants.AndroidAgentPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Shell.RunChecked(Shell.Adb, ["-s", this.Id!, "forward", $"tcp:{port}", $"tcp:{port}"], ct);
        }
    }


    public void UseAgent(string url) => this.AgentUrl = url;

    System.Diagnostics.Process? logging;

    /// <summary>Where this device's app log goes for the run</summary>
    public string LogFile => Path.Combine(options.LogDirectory, $"{platform}.log");

    /// <summary>
    /// Whether the runner streams the app's console into <see cref="LogFile"/> (Android's logcat, the Mac's stdout). The
    /// iPhone's can't be - attached to devicectl's console the app isn't seen over Bluetooth - so its log is fetched from
    /// the app (<see cref="AgentLogCollector"/>).
    /// </summary>
    public bool StreamsLog => platform != Platforms.Ios;

    /// <summary>Stops the log stream started with the app</summary>
    public void StopLogging()
    {
        try
        {
            if (this.logging is { HasExited: false })
                this.logging.Kill(true);
        }
        catch (InvalidOperationException)
        {
        }
    }


    async Task GrantAndroidPermissions(CancellationToken ct)
    {
        string[] permissions =
        [
            "android.permission.BLUETOOTH_SCAN",
            "android.permission.BLUETOOTH_CONNECT",
            "android.permission.BLUETOOTH_ADVERTISE",
            "android.permission.ACCESS_FINE_LOCATION",
            "android.permission.ACCESS_COARSE_LOCATION",
            "android.permission.NEARBY_WIFI_DEVICES",
            "android.permission.ACCESS_LOCAL_NETWORK"
        ];
        // one that doesn't exist on this API level just fails - that is fine
        foreach (var permission in permissions)
            await Shell.Run(Shell.Adb, ["-s", this.Id!, "shell", "pm", "grant", DeviceTestConstants.AppId, permission], ct);
    }


    string Output(string relative, string pattern)
    {
        var dir = Path.Combine(this.Project, "bin", "Debug", relative);
        var found = Directory.Exists(dir)
            ? Directory.EnumerateFileSystemEntries(dir, pattern).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;

        return found ?? throw new InvalidOperationException($"No {pattern} in {dir} - build it first (drop --no-build)");
    }


    static string? Str(JsonElement e, string section, string key)
        => e.TryGetProperty(section, out var s) && s.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
