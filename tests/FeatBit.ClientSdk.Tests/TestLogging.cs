using Microsoft.Extensions.Logging;

namespace FeatBit.ClientSdk.Tests;

/// <summary>A logger factory that remembers every message logged at Error level or above.</summary>
internal sealed class ErrorCapture : ILoggerFactory, ILogger
{
    public readonly List<string> Errors = new();

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }

    public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= LogLevel.Error)
        {
            lock (Errors) Errors.Add(formatter(state, exception));
        }
    }
}
