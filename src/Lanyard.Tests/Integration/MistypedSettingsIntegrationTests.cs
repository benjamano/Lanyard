using System.Collections.Concurrent;
using System.Net;
using Lanyard.Application.Services.ErrorAlerts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// A typo in a setting for watching the site must never be what takes it down.
[TestClass]
public class MistypedSettingsIntegrationTests
{
    private sealed class Log : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }

    [TestMethod]
    [DataRow("ErrorAlerts:Errors", "twenty")]
    [DataRow("ErrorAlerts:WindowMinutes", "5 minutes")]
    [DataRow("ErrorAlerts:QuietMinutes", "99999999999")]
    [DataRow("ErrorAlerts:Enabled", "yes please")]
    [DataRow("Health:RequireRealCompany", "ture")]
    public async Task TheAppStillStarts_WithTheDefault_AndSaysWhichSettingIsWrong(string setting, string value)
    {
        Log log = new();
        using CustomWebApplicationFactory factory = new();
        using WebApplicationFactory<Program> app = factory.WithWebHostBuilder(x => x
            .UseSetting(setting, value)
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log)));

        Assert.AreEqual(HttpStatusCode.OK, (await app.CreateClient().GetAsync("/health")).StatusCode);

        ErrorAlertOptions options = app.Services.GetRequiredService<IOptions<ErrorAlertOptions>>().Value;
        Assert.AreEqual(20, options.Errors);
        Assert.AreEqual(5, options.WindowMinutes);
        Assert.AreEqual(30, options.QuietMinutes);

        string warning = log.Warnings.Single(x => x.Contains(setting, StringComparison.Ordinal));
        Assert.IsFalse(warning.Contains(value, StringComparison.Ordinal), "The value could be a secret pasted in the wrong place.");
    }

    // More minutes than the clock can count back would throw from inside the logging.
    [TestMethod]
    public void AHugeWindow_StillCounts()
    {
        ErrorTally tally = new(Options.Create(new ErrorAlertOptions { WindowMinutes = int.MaxValue }), TimeProvider.System);

        tally.Add(null);

        Assert.AreEqual(1, tally.Read().Count);
    }
}
