using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// Keeps what the host logs at Warning and above
/// </summary>
internal sealed class LogSink : ILoggerProvider, ILogger
{
    public ConcurrentQueue<(string Message, Exception? Error)> Entries { get; } = new();
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (this.IsEnabled(logLevel))
            this.Entries.Enqueue((formatter(state, exception), exception));
    }
    public void Dispose() { }
}
