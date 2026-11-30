namespace Shiny.UniversalHubs.DeviceTests.Runner;

/// <summary>
/// What the scenario running now is doing, while it runs. In a terminal it is one line, rewritten in place; with the
/// output redirected (CI, a log file) it is a line at most every 15 seconds - so a long
/// scenario still shows it is alive without flooding the log.
/// </summary>
public sealed class LiveProgress
{
    static readonly TimeSpan RedirectedInterval = TimeSpan.FromSeconds(15);

    readonly bool inPlace = !Console.IsOutputRedirected;
    DateTimeOffset lastWritten = DateTimeOffset.MinValue;
    int shownLength;


    public void Show(string text)
    {
        var line = "  … " + text;
        if (this.inPlace)
        {
            var width = Math.Max(Console.WindowWidth - 1, 20);
            if (line.Length > width)
                line = line[..(width - 1)] + "…";

            Console.Write("\r" + line.PadRight(this.shownLength));
            this.shownLength = line.Length;
        }
        else if (DateTimeOffset.UtcNow - this.lastWritten >= RedirectedInterval)
        {
            Console.WriteLine(line);
            this.lastWritten = DateTimeOffset.UtcNow;
        }
    }


    /// <summary>
    /// Removes the in-place line before a result is printed
    /// </summary>
    public void Clear()
    {
        if (this.inPlace && this.shownLength > 0)
            Console.Write("\r" + new string(' ', this.shownLength) + "\r");

        this.shownLength = 0;
    }
}
