using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.DeviceTests;

/// <summary>
/// The app's own log, kept in memory for the runner to fetch through the agent (/log?since=n). The iPhone needs it: the
/// runner can't stream its console - launched attached to devicectl's console, the app couldn't be seen over Bluetooth,
/// or scan. Keeps the newest <see cref="Capacity"/> lines; a reader that falls behind is told how many it missed.
/// </summary>
public sealed class DeviceLogBuffer : ILoggerProvider
{
    public const int Capacity = 50_000;

    readonly object gate = new();
    readonly Queue<string> lines = new();
    long next;   // the sequence number the next line gets - lines in the queue are next - Count .. next - 1


    /// <summary>
    /// Every line from <paramref name="since"/> on, the sequence number to ask from next time, and how many lines were
    /// dropped before the reader got to them
    /// </summary>
    public DeviceLog Since(long since)
    {
        lock (this.gate)
        {
            var first = this.next - this.lines.Count;
            var from = Math.Max(since, first);
            var dropped = Math.Max(0, first - since);
            var taken = this.lines.Skip((int)(from - first)).ToList();
            return new DeviceLog(this.next, taken, dropped);
        }
    }


    void Add(string line)
    {
        lock (this.gate)
        {
            this.lines.Enqueue(line);
            this.next++;
            if (this.lines.Count > Capacity)
                this.lines.Dequeue();
        }
    }


    public ILogger CreateLogger(string categoryName) => new BufferLogger(this, categoryName);
    public void Dispose() { }


    sealed class BufferLogger(DeviceLogBuffer buffer, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = $"{DateTimeOffset.Now:HH:mm:ss.fff} {Level(logLevel)}: {category}[{eventId.Id}] {formatter(state, exception)}";
            if (exception != null)
                line += Environment.NewLine + exception;

            buffer.Add(line);
        }

        static string Level(LogLevel level) => level switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            _ => "crit"
        };
    }
}
