using Lanyard.Application.Services.ErrorAlerts;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.ErrorAlerts;

[TestClass]
public class ErrorTallyTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    private static (ErrorTally Tally, ILogger Logger, TestClock Clock) Build(int errors = 20)
    {
        TestClock clock = new(Now);
        ErrorTally tally = new(Microsoft.Extensions.Options.Options.Create(new ErrorAlertOptions { Errors = errors, WindowMinutes = 5 }), clock);

        return (tally, new ErrorTallyLoggerProvider(tally).CreateLogger("Any"), clock);
    }

    [TestMethod]
    public void OnlyErrorsAndWorse_AreCounted()
    {
        var (tally, logger, _) = Build();

        logger.LogInformation("fine");
        logger.LogWarning("expected");
        logger.LogError("broken");
        logger.LogCritical("very broken");

        Assert.AreEqual(2, tally.Read().Count);
        Assert.IsFalse(logger.IsEnabled(LogLevel.None));
    }

    [TestMethod]
    public void ErrorsOlderThanTheWindow_AreForgotten()
    {
        var (tally, logger, clock) = Build();

        logger.LogError("one");
        clock.Advance(TimeSpan.FromMinutes(3));
        logger.LogError("two");
        Assert.AreEqual(2, tally.Read().Count);

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.AreEqual(1, tally.Read().Count);
    }

    [TestMethod]
    public void TheMostCommonKindOfError_IsNamed()
    {
        var (tally, logger, _) = Build();
        Assert.IsNull(tally.Read().MostCommon);

        logger.LogError("no exception");
        Assert.IsNull(tally.Read().MostCommon);

        logger.LogError(new TimeoutException(), "slow");
        logger.LogError(new InvalidOperationException(), "wrong");
        logger.LogError(new AggregateException(new InvalidOperationException()), "wrong, wrapped");
        Assert.AreEqual("InvalidOperationException", tally.Read().MostCommon);
    }

    [TestMethod]
    public async Task WorkMarkedDoNotCount_IsNotCounted_HoweverDeepItGoes()
    {
        var (tally, logger, _) = Build();

        using (ErrorTally.DoNotCount())
        {
            logger.LogError("here");
            await Task.Run(async () =>
            {
                await Task.Yield();
                logger.LogError("on another thread");
            });
        }

        Assert.AreEqual(0, tally.Read().Count);

        logger.LogError("after");
        Assert.AreEqual(1, tally.Read().Count);
    }

    // Somebody else's error at the same moment still counts.
    [TestMethod]
    public async Task DoNotCount_DoesNotHideErrorsFromOtherWork()
    {
        var (tally, logger, _) = Build();
        TaskCompletionSource marked = new();
        TaskCompletionSource logged = new();

        Task alert = Task.Run(async () =>
        {
            using IDisposable quiet = ErrorTally.DoNotCount();
            marked.SetResult();
            await logged.Task;
        });

        await marked.Task;
        logger.LogError("a visitor's page failed");
        logged.SetResult();
        await alert;

        Assert.AreEqual(1, tally.Read().Count);
    }

    [TestMethod]
    public void AFloodOfErrors_IsCappedButStillReachesAnyThreshold()
    {
        var (tally, logger, _) = Build(errors: int.MaxValue);

        for (int i = 0; i < ErrorTally.Most + 5; i++)
        {
            logger.LogError("again");
        }

        Assert.AreEqual(ErrorTally.Most, tally.Read().Count);
        Assert.AreEqual(ErrorTally.Most, new ErrorAlertOptions { Errors = int.MaxValue }.Threshold);
    }
}
