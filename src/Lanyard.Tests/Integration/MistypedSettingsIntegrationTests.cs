using System.Collections.Concurrent;
using System.Net;
using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.ErrorAlerts;
using Lanyard.Application.Services.Notifications;
using Lanyard.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// A typo in a setting must never be what takes the site down.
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
    [DataRow("ErrorAlerts:Errors", "twenty", "20")]
    [DataRow("ErrorAlerts:WindowMinutes", "5 minutes", "5")]
    [DataRow("ErrorAlerts:QuietMinutes", "99999999999", "30")]
    [DataRow("ErrorAlerts:Enabled", "yes please", "True")]
    public async Task TheAppStillStarts_WithTheDefault_AndSaysWhichSettingIsWrong(string setting, string value, string used)
    {
        Log log = new();
        using CustomWebApplicationFactory factory = new();
        using WebApplicationFactory<Program> app = Start(factory, log, setting, value);

        Assert.AreEqual(HttpStatusCode.OK, (await app.CreateClient().GetAsync("/health")).StatusCode);

        ErrorAlertOptions options = app.Services.GetRequiredService<IOptions<ErrorAlertOptions>>().Value;
        Assert.AreEqual(20, options.Errors);
        Assert.AreEqual(5, options.WindowMinutes);
        Assert.AreEqual(30, options.QuietMinutes);

        // The other rows have the development settings file's own answer.
        if (setting == "ErrorAlerts:Enabled")
        {
            Assert.IsTrue(options.Enabled);
        }

        await WaitForWarningAsync(log, setting);
        AssertWarned(log, setting, value, used);
    }

    // All at once, as each server takes seconds to start.
    [TestMethod]
    public async Task TyposElsewhere_DontStopTheAppOrItsPages()
    {
        string[] settings =
        [
            "Kiosks:Health:OfflineAfterMinutes", "Speech:MaxLoadedVoices", "OperationsAlerts:RetentionDays", "Automation:ExecutionLog:RetentionDays",
            "BookingImport:Retention:RetentionDays", "Kiosks:SelfTest:RetentionDays", "Kiosks:Timeline:RetentionDays", "Kiosks:SignIn:RetentionDays",
            "Demo:Enabled", "Demo:ResetTimeUk", "Push:Native:ApnsUseSandbox", "Mcp:Enabled"
        ];

        Log log = new();
        using CustomWebApplicationFactory factory = new();
        using WebApplicationFactory<Program> app = factory.WithWebHostBuilder(x =>
        {
            foreach (string setting in settings)
            {
                x.UseSetting(setting, "oops");
            }

            x.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log));
        });

        HttpClient visitor = app.CreateClient();
        Assert.AreEqual(HttpStatusCode.OK, (await visitor.GetAsync("/health")).StatusCode);
        Assert.IsFalse(app.Services.GetRequiredService<IOptions<DemoOptions>>().Value.Enabled);

        HttpResponseMessage homepage = await visitor.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, homepage.StatusCode);
        Assert.IsFalse((await homepage.Content.ReadAsStringAsync()).Contains("/api/auth/demo-login", StringComparison.Ordinal));

        // Off after a typo: whoever set it was probably turning it off.
        Assert.IsFalse(app.Services.GetRequiredService<IConfiguration>().IsLanyardMcpEnabled());

        // Every signed-in page needs this one.
        using (IServiceScope scope = app.Services.CreateScope())
        {
            Assert.IsNotNull(scope.ServiceProvider.GetRequiredService<IPushSender>());
        }

        foreach (string setting in settings)
        {
            await WaitForWarningAsync(log, setting);
            Assert.IsTrue(log.Warnings.Any(x => x.Contains(setting, StringComparison.Ordinal)), setting);
        }
    }

    // A new install has nobody in it, so the check being on shows as "not ok".
    [TestMethod]
    public async Task AMistypedRequireRealCompany_CountsAsOn()
    {
        Log log = new();
        using CustomWebApplicationFactory factory = new();
        using WebApplicationFactory<Program> app = Start(factory, log, "Health:RequireRealCompany", "ture");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await app.CreateClient().GetAsync("/health")).StatusCode);
        AssertWarned(log, "Health:RequireRealCompany", "ture", "True");
    }

    [TestMethod]
    public async Task ABlankRequireRealCompany_StaysOff()
    {
        Log log = new();
        using CustomWebApplicationFactory factory = new();
        using WebApplicationFactory<Program> app = Start(factory, log, "Health:RequireRealCompany", " ");

        Assert.AreEqual(HttpStatusCode.OK, (await app.CreateClient().GetAsync("/health")).StatusCode);
        Assert.IsFalse(log.Warnings.Any(x => x.Contains("RequireRealCompany", StringComparison.Ordinal)));
    }

    private static WebApplicationFactory<Program> Start(CustomWebApplicationFactory factory, Log log, string setting, string value) =>
        factory.WithWebHostBuilder(x => x
            .UseSetting(setting, value)
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log)));

    // Background services log theirs in the background, so it can come after the page has answered.
    private static async Task WaitForWarningAsync(Log log, string setting)
    {
        for (int tries = 0; tries < 100 && !log.Warnings.Any(x => x.Contains(setting, StringComparison.Ordinal)); tries++)
        {
            await Task.Delay(100);
        }
    }

    private static void AssertWarned(Log log, string setting, string value, string used)
    {
        string warning = log.Warnings.Single(x => x.Contains(setting, StringComparison.Ordinal));
        Assert.IsTrue(warning.Contains($"so {used} is used instead", StringComparison.Ordinal), warning);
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
