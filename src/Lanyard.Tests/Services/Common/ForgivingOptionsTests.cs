using Lanyard.Application.Services;
using Lanyard.Application.Services.BookingImport;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.Common;
using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Notifications;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Common;

// Settings read one by one, so a new one that nobody reads, or a typo, shows up here.
[TestClass]
public class ForgivingOptionsTests
{
    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private static IConfigurationSection Section(string name, params (string Name, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(x => $"{name}:{x.Name}", x => (string?)x.Value))
            .Build()
            .GetSection(name);

    [TestMethod]
    public void Speech()
    {
        SpeechOptions good = new();
        good.Read(Section("Speech", ("VoicesPath", "/voices"), ("MaxLoadedVoices", "3"), ("IdleUnloadMinutes", "11"), ("NumThreads", "4")));

        Assert.AreEqual("/voices", good.VoicesPath);
        Assert.AreEqual(3, good.MaxLoadedVoices);
        Assert.AreEqual(11, good.IdleUnloadMinutes);
        Assert.AreEqual(4, good.NumThreads);
        Assert.AreEqual(0, good.Mistyped.Count);

        SpeechOptions typos = new();
        typos.Read(Section("Speech", ("MaxLoadedVoices", "two"), ("IdleUnloadMinutes", "10m"), ("NumThreads", "x")));

        Assert.AreEqual(2, typos.MaxLoadedVoices);
        Assert.AreEqual(10, typos.IdleUnloadMinutes);
        Assert.AreEqual(2, typos.NumThreads);
        Assert.AreEqual(3, typos.Mistyped.Count);
    }

    [TestMethod]
    public void Demo_IsOffAfterATypo()
    {
        DemoOptions good = new();
        good.Read(Section("Demo", ("Enabled", "true"), ("ResetTimeUk", "05:30")));

        Assert.IsTrue(good.Enabled);
        Assert.AreEqual(new TimeOnly(5, 30), good.ResetTimeUk);
        Assert.AreEqual(0, good.Mistyped.Count);

        DemoOptions typos = new();
        typos.Read(Section("Demo", ("Enabled", "yes"), ("ResetTimeUk", "4 o'clock")));

        Assert.IsFalse(typos.Enabled);
        Assert.AreEqual(new TimeOnly(4, 0), typos.ResetTimeUk);
        CollectionAssert.AreEquivalent(
            new MistypedSetting[] { new("Demo:Enabled", "False"), new("Demo:ResetTimeUk", "04:00") },
            typos.Mistyped.ToArray());
    }

    [TestMethod]
    public void PhonePush()
    {
        NativePushOptions good = new();
        good.Read(Section("Push:Native", ("FcmServiceAccountJson", "json"), ("ApnsKeyId", "key"), ("ApnsTeamId", "team"),
            ("ApnsPrivateKey", "private"), ("ApnsBundleId", "bundle"), ("ApnsUseSandbox", "true")));

        Assert.AreEqual("json", good.FcmServiceAccountJson);
        Assert.AreEqual("key", good.ApnsKeyId);
        Assert.AreEqual("team", good.ApnsTeamId);
        Assert.AreEqual("private", good.ApnsPrivateKey);
        Assert.AreEqual("bundle", good.ApnsBundleId);
        Assert.IsTrue(good.ApnsUseSandbox);
        Assert.AreEqual(0, good.Mistyped.Count);

        NativePushOptions typo = new();
        typo.Read(Section("Push:Native", ("ApnsUseSandbox", "no")));

        Assert.IsFalse(typo.ApnsUseSandbox);
        Assert.AreEqual(new NativePushOptions().ApnsBundleId, typo.ApnsBundleId);
        Assert.AreEqual(1, typo.Mistyped.Count);
    }

    // The privacy page promises these are gone after 90 days, so unlike the others a typo doesn't stop the purge.
    [TestMethod]
    public async Task KioskSignIns_AreStillPurgedAfterATypo_WithAWarningEachTime()
    {
        KioskSignInOptions options = new();
        options.Read(Section("Kiosks:SignIn", ("RetentionDays", "90 days")));
        Assert.AreEqual(90, options.RetentionDays);

        ListLogger<KioskSessionHostedService> log = new();
        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("It got as far as the database."));
        using KioskSessionHostedService service = new(Mock.Of<IKioskSessionService>(), factory.Object, Options.Create(options), TimeProvider.System, log);

        for (int i = 0; i < 2; i++)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.PurgeAsync(DateTime.UtcNow, CancellationToken.None));
        }

        Assert.AreEqual(2, log.Warnings.Count(x => x.Contains("Kiosks:SignIn:RetentionDays", StringComparison.Ordinal) && x.Contains("so 90 is used", StringComparison.Ordinal)));
    }

    // Alerts can name a staff member, and the help promises they go after 90 days.
    [TestMethod]
    public async Task OperationsAlerts_AreStillPurgedAfterATypo_WithAWarningEachTime()
    {
        OperationsAlertOptions options = new();
        options.Read(Section("OperationsAlerts", ("RetentionDays", "90 days")));
        Assert.AreEqual(90, options.RetentionDays);

        ListLogger<OperationsAlertRetentionHostedService> log = new();
        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("It got as far as the database."));
        using OperationsAlertRetentionHostedService service = new(factory.Object, Options.Create(options), TimeProvider.System, log);

        for (int i = 0; i < 2; i++)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.PurgeAsync(DateTime.UtcNow));
        }

        Assert.AreEqual(2, log.Warnings.Count(x => x.Contains("OperationsAlerts:RetentionDays", StringComparison.Ordinal) && x.Contains("so 90 is used", StringComparison.Ordinal)));
    }

    // More days than the calendar goes back would make every purge fail.
    [TestMethod]
    public void AHugeRetention_StillGivesADate()
    {
        KioskSignInOptions options = new();
        options.Read(Section("Kiosks:SignIn", ("RetentionDays", "900000")));

        Assert.IsTrue(DateTime.UtcNow.AddDays(-options.RetentionDays) < DateTime.UtcNow.AddYears(-50));
    }

    [TestMethod]
    public void ARetentionThatCanBeRead_IsUsed()
    {
        KioskSelfTestOptions options = new();
        options.Read(Section("Kiosks:SelfTest", ("RetentionDays", "30")));

        ListLogger<string> log = new();
        Assert.AreEqual(30, options.RetentionDays);
        Assert.IsFalse(options.KeepsEverything(log));
        Assert.AreEqual(0, log.Warnings.Count);
    }

    // The default could be shorter than what was meant, and a purge can't be undone.
    [TestMethod]
    public async Task ATypoInARetention_DeletesNothing_WithAWarningEachTime()
    {
        // Strict and never set up, so going anywhere near the database fails the test.
        ISystemDbContextFactory factory = new Mock<ISystemDbContextFactory>(MockBehavior.Strict).Object;
        TimeProvider clock = TimeProvider.System;

        await CheckAsync<KioskSelfTestOptions, KioskSelfTestRetentionHostedService>(KioskSelfTestOptions.SectionName,
            (options, log) => new(factory, options, log), (service, ct) => service.PurgeAsync(DateTime.UtcNow, ct));
        await CheckAsync<AutomationExecutionLogOptions, AutomationExecutionRetentionHostedService>(AutomationExecutionLogOptions.SectionName,
            (options, log) => new(factory, options, log), (service, ct) => service.PurgeAsync(DateTime.UtcNow, ct));
        await CheckAsync<BookingImportRetentionOptions, BookingImportRetentionHostedService>(BookingImportRetentionOptions.SectionName,
            (options, log) => new(factory, options, log), (service, ct) => service.PurgeAsync(DateTime.UtcNow, ct));
        await CheckAsync<KioskTimelineOptions, KioskEventHostedService>(KioskTimelineOptions.SectionName,
            (options, log) => new(new KioskEventLog(clock, Mock.Of<IHostApplicationLifetime>()), Mock.Of<IProjectionProgramRunnerService>(), factory, options, clock, log),
            (service, ct) => service.PurgeAsync(DateTime.UtcNow, ct));
    }

    private static async Task CheckAsync<TOptions, TService>(string section, Func<IOptions<TOptions>, ILogger<TService>, TService> create, Func<TService, CancellationToken, Task<int>> purge)
        where TOptions : RetentionOptions, new()
        where TService : BackgroundService
    {
        TOptions options = new();
        options.Read(Section(section, ("RetentionDays", "1 year")));

        ListLogger<TService> log = new();
        using TService service = create(Options.Create(options), log);

        Assert.AreEqual(0, await purge(service, CancellationToken.None));
        Assert.AreEqual(0, await purge(service, CancellationToken.None));
        Assert.AreEqual(2, log.Warnings.Count(x => x.Contains($"{section}:RetentionDays", StringComparison.Ordinal)), section);
    }
}
