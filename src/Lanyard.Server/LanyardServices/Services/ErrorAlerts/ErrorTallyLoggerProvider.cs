using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.ErrorAlerts;

// Hears everything the app logs and counts the errors. It takes nothing that itself needs a logger,
// because the app builds this in order to make its loggers.
[ProviderAlias("ErrorAlerts")]
public sealed class ErrorTallyLoggerProvider(ErrorTally tally) : ILoggerProvider
{
    private readonly CountingLogger _logger = new(tally);

    public ILogger CreateLogger(string categoryName) => _logger;

    public void Dispose()
    {
    }

    private sealed class CountingLogger(ErrorTally tally) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Error or LogLevel.Critical;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                tally.Add(exception);
            }
        }
    }
}
