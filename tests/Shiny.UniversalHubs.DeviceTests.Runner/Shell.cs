using System.Diagnostics;

namespace Shiny.UniversalHubs.DeviceTests.Runner;

public sealed record ShellResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => this.ExitCode == 0;
    public override string ToString() => $"exit {this.ExitCode}: {this.StdOut}{this.StdErr}".Trim();
}


public static class Shell
{
    public static bool Verbose { get; set; }


    public static async Task<ShellResult> Run(string fileName, IEnumerable<string> args, CancellationToken cancellationToken = default)
    {
        var list = args.ToList();
        if (Verbose)
            Console.WriteLine($"  $ {fileName} {String.Join(' ', list)}");

        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in list)
            psi.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {fileName}");
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return new ShellResult(process.ExitCode, await stdout, await stderr);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // the tool isn't installed / on the PATH
            return new ShellResult(-1, "", ex.Message);
        }
    }


    /// <summary>
    /// Starts a long-running command (a device's log stream) writing everything it prints to <paramref name="logFile"/>
    /// </summary>
    public static Process? StartLogging(string fileName, IEnumerable<string> args, string logFile)
    {
        var list = args.ToList();
        if (Verbose)
            Console.WriteLine($"  $ {fileName} {String.Join(' ', list)} > {logFile}");

        Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in list)
            psi.ArgumentList.Add(arg);

        try
        {
            var process = Process.Start(psi);
            if (process == null)
                return null;

            var writer = new StreamWriter(logFile, append: false) { AutoFlush = true };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (writer) writer.WriteLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (writer) writer.WriteLine(e.Data); };
            process.Exited += (_, _) => { lock (writer) writer.Dispose(); };
            process.EnableRaisingEvents = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }


    public static async Task<string> RunChecked(string fileName, IEnumerable<string> args, CancellationToken cancellationToken = default)
    {
        var list = args.ToList();
        var result = await Run(fileName, list, cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException($"{fileName} {String.Join(' ', list)} failed - {result}");

        return result.StdOut;
    }


    public static string Adb
    {
        get
        {
            var sdk = Environment.GetEnvironmentVariable("ANDROID_HOME")
                ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Android", "sdk");

            var path = Path.Combine(sdk, "platform-tools", "adb");
            return File.Exists(path) ? path : "adb";
        }
    }
}
