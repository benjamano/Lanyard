using Lanyard.App.Services.Undo;
using Lanyard.Infrastructure.DTO;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// The Undo toast's rules: a held action only happens when its window closes, Undo means it never
// happens, and nothing waits for longer than it should.
[TestClass]
public class UndoServiceTests
{
    private const string Key = "Announcement:7";

    private readonly ManualTimeProvider _time = new();

    private UndoService CreateService(UndoShutdownFlush? shutdown = null) => new(_time, NullLogger<UndoService>.Instance, shutdown);

    // An action that counts how often it ran, and a page that counts how often it was asked to reload.
    private sealed class Probe
    {
        public int Commits { get; private set; }
        public int Refreshes { get; private set; }
        public string? Error { get; set; }

        public UndoRequest Hold(string message = "Deleted “Fire drill”", string key = Key) => new()
        {
            Message = message,
            Keys = [key],
            Commit = () =>
            {
                Commits++;
                return Task.FromResult(Error);
            },
            Refresh = Callback()
        };

        private EventCallback Callback() => new(null, (Func<Task>)(() =>
        {
            Refreshes++;
            return Task.CompletedTask;
        }));
    }

    [TestMethod]
    public void Offer_ShowsTheToast_AndKeepsTheRowOffScreen_WithoutDoingAnything()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        int changes = 0;
        undo.Changed += () => changes++;

        undo.Offer(probe.Hold());

        Assert.AreEqual("Deleted “Fire drill”", undo.Current?.Message);
        Assert.IsTrue(undo.Current!.CanUndo);
        Assert.IsFalse(undo.Current.IsPaused);
        Assert.IsTrue(undo.IsHeld(Key));
        Assert.IsFalse(undo.IsHeld("Announcement:8"));
        Assert.AreEqual(0, probe.Commits);
        Assert.AreEqual(1, changes);
    }

    [TestMethod]
    public void WindowClosing_DoesItForReal_AndClearsTheToast()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());

        _time.Advance(UndoService.Window - TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(0, probe.Commits);

        _time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.AreEqual(1, probe.Commits);
        Assert.IsNull(undo.Current);
        Assert.IsFalse(undo.IsHeld(Key));
        // The row is already gone, so the page isn't asked to load again.
        Assert.AreEqual(0, probe.Refreshes);
    }

    [TestMethod]
    public async Task Undo_PutsItBack_AndItNeverHappens()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());
        _time.Advance(TimeSpan.FromSeconds(3));

        bool undone = await undo.UndoAsync();

        Assert.IsTrue(undone);
        Assert.IsFalse(undo.IsHeld(Key));
        Assert.AreEqual(1, probe.Refreshes);
        Assert.AreEqual("Undone", undo.Current?.Message);
        Assert.IsFalse(undo.Current!.CanUndo);

        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.AreEqual(0, probe.Commits);
        Assert.IsNull(undo.Current, "The confirmation goes away on its own.");
    }

    [TestMethod]
    public async Task Undo_AfterTheWindowClosed_DoesNothing()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());
        _time.Advance(UndoService.Window);

        Assert.IsFalse(await undo.UndoAsync());
        Assert.AreEqual(1, probe.Commits);
        Assert.AreEqual(0, probe.Refreshes);
    }

    [TestMethod]
    public async Task SecondOffer_DoesTheFirstAtOnce_AndUndoOnlyReachesTheSecond()
    {
        UndoService undo = CreateService();
        Probe first = new();
        Probe second = new();
        undo.Offer(first.Hold("Deleted “One”", "Announcement:1"));
        _time.Advance(TimeSpan.FromSeconds(1));

        undo.Offer(second.Hold("Deleted “Two”", "Announcement:2"));

        Assert.AreEqual(1, first.Commits);
        Assert.IsFalse(undo.IsHeld("Announcement:1"));
        Assert.AreEqual("Deleted “Two”", undo.Current?.Message);
        Assert.IsTrue(undo.IsHeld("Announcement:2"));

        // The second gets a whole window of its own, not what was left of the first's.
        _time.Advance(UndoService.Window - TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, second.Commits);

        Assert.IsTrue(await undo.UndoAsync());
        Assert.AreEqual(0, second.Commits);
        Assert.AreEqual(1, first.Commits);
    }

    [TestMethod]
    public async Task Offer_ForARowAlreadyOnItsWayOut_IsIgnored_AndTheFirstCanStillBeUndone()
    {
        // The click that removed it arriving twice: a slow connection hasn't taken the row off
        // their screen yet, so they press again.
        UndoService undo = CreateService();
        Probe first = new();
        Probe again = new();
        Assert.IsTrue(undo.Offer(first.Hold()));
        long shown = undo.Current!.Id;
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.IsFalse(undo.Offer(again.Hold()));

        Assert.AreEqual(0, first.Commits, "The first must not be settled by its own echo.");
        Assert.AreEqual(shown, undo.Current?.Id, "Still the first toast, with the time it had left.");
        Assert.IsTrue(undo.IsHeld(Key));

        _time.Advance(UndoService.Window - TimeSpan.FromSeconds(2) - TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(0, first.Commits);

        Assert.IsTrue(await undo.UndoAsync());
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.AreEqual(0, first.Commits);
        Assert.AreEqual(0, again.Commits);
        Assert.IsFalse(undo.IsHeld(Key));
    }

    [TestMethod]
    public async Task Offer_ForARowStillBeingSaved_IsIgnored_UntilItHasLanded()
    {
        UndoService undo = CreateService();
        TaskCompletionSource<string?> saving = new();
        Probe again = new();
        undo.Offer(new UndoRequest { Message = "Deleted “Fire drill”", Keys = [Key], Commit = () => saving.Task });
        _time.Advance(UndoService.Window);
        Assert.IsTrue(undo.IsHeld(Key), "Held until the save has landed.");

        Assert.IsFalse(undo.Offer(again.Hold()));
        Assert.IsNull(undo.Current);

        saving.SetResult("It's pinned to Home.");
        await undo.FlushAsync();

        // It failed, so the row is back on the page and can be removed again.
        Assert.IsTrue(undo.Offer(again.Hold()));
    }

    [TestMethod]
    public void Offer_RightAfterAnother_IsIgnored_SoADoubleClickCannotSettleTheFirst()
    {
        // The first click takes the row away and the next row moves up under the pointer, so the
        // second click of a double-click lands on a different row.
        UndoService undo = CreateService();
        Probe first = new();
        Probe second = new();
        undo.Offer(first.Hold("Deleted “One”", "Announcement:1"));
        _time.Advance(UndoService.RepeatGuard - TimeSpan.FromMilliseconds(1));

        Assert.IsFalse(undo.Offer(second.Hold("Deleted “Two”", "Announcement:2")));

        Assert.AreEqual(0, first.Commits);
        Assert.AreEqual("Deleted “One”", undo.Current?.Message);
        Assert.IsFalse(undo.IsHeld("Announcement:2"), "The page leaves the second row where it is.");

        // A deliberate second removal still goes through, and settles the first as before.
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.IsTrue(undo.Offer(second.Hold("Deleted “Two”", "Announcement:2")));
        Assert.AreEqual(1, first.Commits);
        Assert.AreEqual("Deleted “Two”", undo.Current?.Message);
    }

    [TestMethod]
    public void Offer_ThatWasIgnored_DoesNotMoveTheGuardOn()
    {
        // Someone clicking steadily, a little too fast, still gets every other click through.
        UndoService undo = CreateService();
        undo.Offer(new Probe().Hold(key: "Announcement:1"));

        _time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.IsFalse(undo.Offer(new Probe().Hold(key: "Announcement:2")));

        _time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.IsTrue(undo.Offer(new Probe().Hold(key: "Announcement:3")));
    }

    [TestMethod]
    public void Hold_SaysWhetherItWasTakenUp()
    {
        UndoService undo = CreateService();
        Func<Task<Result<bool>>> delete = () => Task.FromResult(Result<bool>.Ok(true));

        Assert.IsTrue(undo.Hold("Deleted “One”", "Announcement:1", delete, "Couldn't delete “One”", default));
        Assert.IsFalse(undo.Hold("Deleted “Two”", "Announcement:2", delete, "Couldn't delete “Two”", default));
    }

    [TestMethod]
    public void DecidingToLeave_LastsUntilEveryLeaveGuardHasAnswered()
    {
        UndoService undo = CreateService();
        Assert.IsFalse(undo.IsDecidingToLeave);

        IDisposable one = undo.DecidingToLeave();
        IDisposable two = undo.DecidingToLeave();
        Assert.IsTrue(undo.IsDecidingToLeave);

        one.Dispose();
        one.Dispose();
        Assert.IsTrue(undo.IsDecidingToLeave, "Answering twice doesn't answer for the other guard.");

        two.Dispose();
        Assert.IsFalse(undo.IsDecidingToLeave);
    }

    [TestMethod]
    public async Task Flush_DoesItNow_AndWaitsUntilItIsDone()
    {
        UndoService undo = CreateService();
        TaskCompletionSource<string?> saving = new();
        undo.Offer(new UndoRequest { Message = "Deleted “Fire drill”", Keys = [Key], Commit = () => saving.Task });

        Task flush = undo.FlushAsync();

        Assert.IsNull(undo.Current);
        Assert.IsFalse(flush.IsCompleted, "Leaving the page has to wait for the delete to land.");
        Assert.IsTrue(undo.IsHeld(Key), "Still off screen while it saves.");

        saving.SetResult(null);
        await flush;

        Assert.IsFalse(undo.IsHeld(Key));
    }

    [TestMethod]
    public async Task Flush_WithNothingWaiting_IsImmediate()
    {
        UndoService undo = CreateService();

        Task flush = undo.FlushAsync();

        Assert.IsTrue(flush.IsCompletedSuccessfully);
        await flush;
    }

    [TestMethod]
    public void FailedCommit_PutsTheRowBack_AndSaysWhy()
    {
        UndoService undo = CreateService();
        Probe probe = new() { Error = "Couldn't delete “Fire drill”: it's pinned to Home." };
        List<string> failures = [];
        undo.Failed += failures.Add;
        undo.Offer(probe.Hold());

        _time.Advance(UndoService.Window);

        Assert.IsFalse(undo.IsHeld(Key));
        Assert.AreEqual(1, probe.Refreshes);
        CollectionAssert.AreEqual(new[] { "Couldn't delete “Fire drill”: it's pinned to Home." }, failures);
        Assert.IsNull(undo.Current);
    }

    [TestMethod]
    public void CommitThatThrows_CountsAsFailed()
    {
        UndoService undo = CreateService();
        List<string> failures = [];
        int refreshes = 0;
        undo.Failed += failures.Add;
        undo.Offer(new UndoRequest
        {
            Message = "Deleted “Fire drill”",
            Keys = [Key],
            Commit = () => throw new InvalidOperationException("database is on fire"),
            Refresh = new EventCallback(null, (Action)(() => refreshes++))
        });

        _time.Advance(UndoService.Window);

        Assert.IsFalse(undo.IsHeld(Key));
        Assert.AreEqual(1, refreshes);
        Assert.HasCount(1, failures);
        Assert.DoesNotContain("database is on fire", failures[0], "Exception text isn't for the person using the page.");
    }

    [TestMethod]
    public void Pause_StopsTheClock_AndResumeCarriesOnFromThere()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());
        _time.Advance(UndoService.Window - TimeSpan.FromSeconds(3));

        undo.Pause();

        Assert.IsTrue(undo.Current!.IsPaused);
        _time.Advance(TimeSpan.FromSeconds(50));
        Assert.AreEqual(0, probe.Commits, "Nothing happens while the pointer is on the toast.");

        undo.Resume();

        Assert.IsFalse(undo.Current!.IsPaused);
        _time.Advance(TimeSpan.FromSeconds(2.9));
        Assert.AreEqual(0, probe.Commits);
        _time.Advance(TimeSpan.FromSeconds(0.1));
        Assert.AreEqual(1, probe.Commits);
    }

    [TestMethod]
    public void Pause_Twice_DoesNotLoseTime_AndResumeWithoutPauseIsHarmless()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());

        undo.Resume();
        _time.Advance(TimeSpan.FromSeconds(2));
        undo.Pause();
        _time.Advance(TimeSpan.FromSeconds(30));
        undo.Pause();
        undo.Resume();
        undo.Resume();

        _time.Advance(UndoService.Window - TimeSpan.FromSeconds(2) - TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(0, probe.Commits);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(1, probe.Commits);
    }

    [TestMethod]
    public async Task Undo_WhilePaused_StillPutsItBack()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());
        undo.Pause();

        Assert.IsTrue(await undo.UndoAsync());

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(0, probe.Commits);
    }

    [TestMethod]
    public void Pause_HoldsItBackForAMinuteAtMost_ThenTheClockCarriesOn()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());
        _time.Advance(TimeSpan.FromSeconds(3));
        undo.Pause();

        _time.Advance(UndoService.LongestPause - TimeSpan.FromMilliseconds(1));
        Assert.IsTrue(undo.Current!.IsPaused);

        _time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.IsFalse(undo.Current!.IsPaused, "A pointer left resting on the toast can't hold the action back for good.");
        Assert.AreEqual(0, probe.Commits, "They still get what was left of the window.");

        _time.Advance(UndoService.Window - TimeSpan.FromSeconds(3));
        Assert.AreEqual(1, probe.Commits);
        Assert.IsNull(undo.Current);
    }

    [TestMethod]
    public void Pause_IsUsedUpAcrossSeveralPauses_AndThenDoesNothing()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());

        undo.Pause();
        _time.Advance(UndoService.LongestPause - TimeSpan.FromSeconds(10));
        undo.Resume();
        undo.Pause();
        _time.Advance(TimeSpan.FromSeconds(10));

        Assert.IsFalse(undo.Current!.IsPaused, "Ten seconds were left to pause with, and they're gone.");

        undo.Pause();

        Assert.IsFalse(undo.Current!.IsPaused);
        _time.Advance(UndoService.Window);
        Assert.AreEqual(1, probe.Commits);
    }

    [TestMethod]
    public void Pause_StartsAfreshForTheNextOffer()
    {
        UndoService undo = CreateService();
        Probe first = new();
        Probe second = new();
        undo.Offer(first.Hold());
        undo.Pause();
        _time.Advance(UndoService.LongestPause);

        undo.Offer(second.Hold(key: "Announcement:8"));
        undo.Pause();

        Assert.IsTrue(undo.Current!.IsPaused);
        _time.Advance(UndoService.LongestPause - TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, second.Commits);
    }

    [TestMethod]
    public void TimerAlreadyOnItsWay_WhenTheClockWasStopped_DoesNothing()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());
        undo.Pause();
        undo.Resume();

        // The pause stopped the first window's timer, but its callback had already set off.
        _time.FireStopped();

        Assert.AreEqual(0, probe.Commits, "Only the timer that is running now may close the window.");
        Assert.IsNotNull(undo.Current);

        _time.Advance(UndoService.Window);
        Assert.AreEqual(1, probe.Commits);
    }

    [TestMethod]
    public async Task Commits_RunOneAtATime_InTheOrderTheyWereAsked()
    {
        UndoService undo = CreateService();
        List<string> log = [];
        TaskCompletionSource<string?> firstSaving = new();

        undo.Offer(new UndoRequest
        {
            Message = "Deleted “One”",
            Keys = ["Announcement:1"],
            Commit = () =>
            {
                log.Add("one starts");
                return firstSaving.Task;
            }
        });
        _time.Advance(UndoService.RepeatGuard);
        undo.Offer(new UndoRequest
        {
            Message = "Deleted “Two”",
            Keys = ["Announcement:2"],
            Commit = () =>
            {
                log.Add("two starts");
                return Task.FromResult<string?>(null);
            }
        });

        Task flush = undo.FlushAsync();

        CollectionAssert.AreEqual(new[] { "one starts" }, log, "Two waits for one to finish.");

        firstSaving.SetResult(null);
        await flush;

        CollectionAssert.AreEqual(new[] { "one starts", "two starts" }, log);
        Assert.IsFalse(undo.IsHeld("Announcement:1"));
        Assert.IsFalse(undo.IsHeld("Announcement:2"));
    }

    [TestMethod]
    public void Attach_MakesUndoAvailable_AndRunsHeldActionsThroughTheScreen()
    {
        UndoService undo = CreateService();
        bool insideScreen = false;
        bool committedInsideScreen = false;

        Assert.IsFalse(undo.IsAvailable, "With no toast on screen, callers ask first instead.");

        IDisposable attachment = undo.Attach(async work =>
        {
            insideScreen = true;
            try
            {
                await work();
            }
            finally
            {
                insideScreen = false;
            }
        });

        Assert.IsTrue(undo.IsAvailable);

        undo.Offer(new UndoRequest
        {
            Message = "Deleted “Fire drill”",
            Keys = [Key],
            Commit = () =>
            {
                committedInsideScreen = insideScreen;
                return Task.FromResult<string?>(null);
            }
        });
        _time.Advance(UndoService.Window);

        Assert.IsTrue(committedInsideScreen);

        attachment.Dispose();

        Assert.IsFalse(undo.IsAvailable);
    }

    [TestMethod]
    public void Attach_ASecondScreen_IsNotDetachedByTheFirstLeaving()
    {
        UndoService undo = CreateService();

        IDisposable first = undo.Attach(work => work());
        IDisposable second = undo.Attach(work => work());
        first.Dispose();

        Assert.IsTrue(undo.IsAvailable);

        second.Dispose();

        Assert.IsFalse(undo.IsAvailable);
    }

    [TestMethod]
    public async Task Shutdown_DoesEverythingStillWaiting_AcrossSessions()
    {
        UndoShutdownFlush shutdown = new();
        UndoService mine = CreateService(shutdown);
        UndoService theirs = CreateService(shutdown);
        UndoService idle = CreateService(shutdown);
        Probe myDelete = new();
        Probe theirDelete = new();
        mine.Offer(myDelete.Hold(key: "Announcement:1"));
        theirs.Offer(theirDelete.Hold(key: "Announcement:2"));

        await shutdown.StoppingAsync(CancellationToken.None);

        Assert.AreEqual(1, myDelete.Commits);
        Assert.AreEqual(1, theirDelete.Commits);
        Assert.IsNull(mine.Current);
        Assert.IsNull(idle.Current);
    }

    [TestMethod]
    public async Task Shutdown_ForgetsSessionsThatHaveNothingWaiting()
    {
        UndoShutdownFlush shutdown = new();
        UndoService undo = CreateService(shutdown);
        Probe probe = new();
        undo.Offer(probe.Hold());
        Assert.AreEqual(1, shutdown.Waiting);

        _time.Advance(UndoService.Window);
        Assert.AreEqual(0, shutdown.Waiting);

        undo.Offer(probe.Hold());
        await undo.UndoAsync();
        Assert.AreEqual(0, shutdown.Waiting);

        _time.Advance(UndoService.RepeatGuard);
        undo.Offer(probe.Hold());
        undo.Dispose();
        Assert.AreEqual(0, shutdown.Waiting);
    }

    [TestMethod]
    public void Dispose_StopsTheClock()
    {
        UndoService undo = CreateService();
        Probe probe = new();
        undo.Offer(probe.Hold());

        undo.Dispose();
        _time.Advance(UndoService.Window);

        Assert.AreEqual(0, probe.Commits, "Its session has ended; the services it would call are gone.");
    }

    [TestMethod]
    public void Hold_TurnsAFailedResultIntoWhatWentWrong()
    {
        UndoService undo = CreateService();
        List<string> failures = [];
        undo.Failed += failures.Add;

        undo.Hold("Deleted “Fire drill”", Key, () => Task.FromResult(Result<bool>.Fail("It's pinned to Home.")), "Couldn't delete “Fire drill”", default);
        _time.Advance(UndoService.Window);
        undo.Hold("Deleted “Fire drill”", Key, () => Task.FromResult(new Result<bool> { IsSuccess = false }), "Couldn't delete “Fire drill”", default);
        _time.Advance(UndoService.Window);
        undo.Hold("Deleted “Fire drill”", Key, () => Task.FromResult(Result<bool>.Ok(true)), "Couldn't delete “Fire drill”", default);
        _time.Advance(UndoService.Window);

        CollectionAssert.AreEqual(new[] { "Couldn't delete “Fire drill”: It's pinned to Home.", "Couldn't delete “Fire drill”." }, failures);
    }

    [TestMethod]
    public void UndoKey_IsTheSameForTheSameRow_AndDifferentAcrossKinds()
    {
        Guid id = Guid.NewGuid();

        Assert.AreEqual(UndoKey.For<Lanyard.Infrastructure.Models.Announcement>(id), UndoKey.For<Lanyard.Infrastructure.Models.Announcement>(id));
        Assert.AreNotEqual(UndoKey.For<Lanyard.Infrastructure.Models.Announcement>(id), UndoKey.For<Lanyard.Infrastructure.Models.Playlist>(id));
        Assert.AreNotEqual(UndoKey.For<Lanyard.Infrastructure.Models.Playlist>(id, 1), UndoKey.For<Lanyard.Infrastructure.Models.Playlist>(id, 2));
    }

    // A clock the test moves by hand. Timers fire, in order, as time passes them.
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ManualTimer timer = new(this, callback, state);
            timer.Change(dueTime, period);

            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            long target = GetTimestamp() + by.Ticks;

            while (true)
            {
                ManualTimer? next;

                lock (_timers)
                {
                    next = _timers.Where(x => x.DueAt is long due && due <= target).OrderBy(x => x.DueAt).FirstOrDefault();
                }

                if (next is null)
                {
                    break;
                }

                Interlocked.Exchange(ref _ticks, Math.Max(GetTimestamp(), next.DueAt!.Value));
                next.Fire();
            }

            Interlocked.Exchange(ref _ticks, target);
        }

        // A timer's callback can already be on its way when the timer is stopped: this runs those.
        public void FireStopped()
        {
            List<ManualTimer> stopped;

            lock (_timers)
            {
                stopped = [.. _timers.Where(x => x.WasStopped)];
            }

            foreach (ManualTimer timer in stopped)
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public long? DueAt { get; private set; }

            // Stopped before it went off.
            public bool WasStopped { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetTimestamp() + dueTime.Ticks;
                return true;
            }

            // One shot: the service never asks for a repeating timer.
            public void Fire()
            {
                DueAt = null;
                callback(state);
            }

            public void Dispose()
            {
                WasStopped |= DueAt is not null;
                DueAt = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
