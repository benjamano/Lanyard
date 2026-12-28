using Lanyard.Shared.Diagnostics;
using Lanyard.Shared.DTO;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Diagnostics;

[TestClass]
public class KioskLogFilesTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"kiosk-log-{Guid.NewGuid():N}");

    [TestCleanup]
    public void CleanUp()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private KioskLogWriter NewWriter(KioskLogWriterOptions? options = null, Func<long?>? freeBytes = null, Action<string>? prepare = null) =>
        new(_folder, options, new TestClock(Now), freeBytes ?? (() => null), prepare);

    private void Write(params (DateTime At, string Level, string Message)[] lines)
    {
        KioskLogWriter writer = NewWriter();

        foreach ((DateTime at, string level, string message) in lines)
        {
            writer.Add(at, level, "Test", message);
        }

        writer.Complete(TimeSpan.FromSeconds(10));
    }

    private KioskLogPageDTO Search(KioskLogSearchDTO? search = null) => KioskLogReader.Search(_folder, search ?? new());

    private static string[] Messages(KioskLogPageDTO page) => [.. page.Lines.Select(x => x.Message)];

    private string[] FileNames() => [.. Directory.GetFiles(_folder).Select(x => Path.GetFileName(x)).Order()];

    [TestMethod]
    public void LinesFromBeforeARestart_AreStillThere()
    {
        Write((Now.AddMinutes(-5), "Information", "before"));
        Write((Now, "Error", "after"));

        KioskLogPageDTO page = Search();

        CollectionAssert.AreEqual(new[] { "before", "after" }, Messages(page));
        Assert.AreEqual("Error", page.Lines[1].Level);
        Assert.AreEqual(Now, page.Lines[1].TimestampUtc);
        Assert.IsNull(page.Before);
    }

    [TestMethod]
    public void Search_KeepsToTheTimesLevelAndWords()
    {
        Write(
            (Now.AddDays(-2), "Error", "two days ago"),
            (Now.AddHours(-2), "Warning", "camera lost"),
            (Now.AddHours(-1), "Information", "camera found"),
            (Now, "Critical", "crashed"));

        CollectionAssert.AreEqual(new[] { "camera lost", "camera found" }, Messages(Search(new() { FromUtc = Now.AddHours(-2), ToUtc = Now.AddHours(-1) })));
        CollectionAssert.AreEqual(new[] { "two days ago", "crashed" }, Messages(Search(new() { MinimumLevel = "Error" })));
        CollectionAssert.AreEqual(new[] { "two days ago", "camera lost", "crashed" }, Messages(Search(new() { MinimumLevel = "Warning" })));
        CollectionAssert.AreEqual(new[] { "camera lost" }, Messages(Search(new() { MinimumLevel = "Warning", Contains = "CAMERA" })));
    }

    [TestMethod]
    public void Paging_GivesEveryLineOnce_AcrossDays_WhileMoreAreWritten()
    {
        Write([.. Enumerable.Range(0, 10).Select(i => (Now.AddDays(i < 5 ? -1 : 0).AddSeconds(i), "Information", $"line {i}"))]);

        List<string> seen = [];
        string? before = null;

        do
        {
            KioskLogPageDTO page = Search(new() { MaxLines = 3, Before = before });
            seen.InsertRange(0, Messages(page));
            before = page.Before;
            Write((Now.AddMinutes(1), "Information", "written meanwhile"));
        }
        while (before != null);

        CollectionAssert.AreEqual(Enumerable.Range(0, 10).Select(i => $"line {i}").ToArray(), seen);
    }

    [TestMethod]
    public void APageStaysUnderTheSizeLimit()
    {
        Write([.. Enumerable.Range(0, 200).Select(i => (Now.AddSeconds(i), "Information", new string('é', 1500)))]);

        KioskLogPageDTO page = Search();

        Assert.IsTrue(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(page).Length < 200 * 1024);
        Assert.IsNotNull(page.Before);
        Assert.IsTrue(page.Lines.Count > 1);
    }

    [TestMethod]
    public void StoppingEarly_SaysWhereToCarryOn()
    {
        Write((Now.AddDays(-1), "Information", "yesterday"), (Now, "Information", "today"));

        KioskLogPageDTO first = KioskLogReader.Search(_folder, new(), keepGoing: () => false);
        CollectionAssert.AreEqual(new[] { "today" }, Messages(first));
        CollectionAssert.AreEqual(new[] { "yesterday" }, Messages(Search(new() { Before = first.Before })));
    }

    [TestMethod]
    public void HalfALineFromAPowerCut_CostsOnlyThatLine()
    {
        Write((Now, "Information", "first"));
        File.AppendAllText(KioskLogFiles.PathFor(_folder, DateOnly.FromDateTime(Now)), "{\"t\":\"2026-12-28T12:00\0\0");
        Write((Now, "Information", "second"));

        CollectionAssert.AreEqual(new[] { "first", "second" }, Messages(Search()));
    }

    [TestMethod]
    public void FilesPastTheirDays_AreDeleted_AndNothingElseIs()
    {
        Directory.CreateDirectory(_folder);

        foreach (string name in new[] { "kiosk-20261213.log", "kiosk-20261214.log", "kiosk-20261215.log", "kiosk-notes.log", "other.txt" })
        {
            File.WriteAllText(Path.Combine(_folder, name), string.Empty);
        }

        Write((Now, "Information", "today"));

        CollectionAssert.AreEqual(new[] { "kiosk-20261215.log", "kiosk-20261228.log", "kiosk-notes.log", "other.txt" }, FileNames());
    }

    [TestMethod]
    public void WithTheDiskNearlyFull_OldFilesGoFirst_ThenWritingStops()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "kiosk-20261226.log"), "some room");
        File.WriteAllText(Path.Combine(_folder, "kiosk-20261227.log"), string.Empty);

        // Room again once the older of the two has gone.
        KioskLogWriter writer = NewWriter(new() { MinimumFreeBytes = 10 }, freeBytes: () => File.Exists(Path.Combine(_folder, "kiosk-20261226.log")) ? 5 : 14);
        writer.Add(Now, "Information", "Test", "kept");
        writer.Complete(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(new[] { "kiosk-20261227.log", "kiosk-20261228.log" }, FileNames());

        KioskLogWriter full = NewWriter(freeBytes: () => 5);
        full.Add(Now, "Error", "Test", "no room");
        full.Complete(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, full.Lost);

        // Deleting what's left couldn't make enough room, so it's still there.
        CollectionAssert.AreEqual(new[] { "kiosk-20261227.log", "kiosk-20261228.log" }, FileNames());
        CollectionAssert.AreEqual(new[] { "kept" }, Messages(Search()));
    }

    [TestMethod]
    public void ADaysFile_StopsGrowing_ButKeepsRoomForErrors()
    {
        KioskLogWriter writer = NewWriter(new() { MaxBytesPerDay = 500, MaxBytesPerDayWithWarnings = 2000 });

        for (int i = 0; i < 100; i++)
        {
            writer.Add(Now, "Information", "Test", "chatter");
        }

        writer.Add(Now, "Error", "Test", "it broke");
        writer.Complete(TimeSpan.FromSeconds(10));

        string[] messages = Messages(Search());
        Assert.AreEqual("it broke", messages[^1]);
        Assert.IsTrue(messages.Length < 20, $"{messages.Length} lines");
    }

    [TestMethod]
    public void AFolderThatCantBeMade_LosesLines_AndNothingThrows()
    {
        bool broken = true;
        KioskLogWriter writer = NewWriter(new() { RetryAfterFailure = TimeSpan.Zero }, prepare: path =>
        {
            if (Volatile.Read(ref broken))
            {
                throw new UnauthorizedAccessException();
            }

            Directory.CreateDirectory(path);
        });

        writer.Add(Now, "Information", "Test", "lost");
        Assert.IsTrue(SpinWait.SpinUntil(() => writer.Lost == 1, TimeSpan.FromSeconds(10)));

        Volatile.Write(ref broken, false);
        writer.Add(Now, "Information", "Test", "saved");
        writer.Complete(TimeSpan.FromSeconds(10));

        // The gap is in the log, so it doesn't look like a quiet kiosk.
        CollectionAssert.AreEqual(new[] { "Log lines lost before this one: 1.", "saved" }, Messages(Search()));
    }

    [TestMethod]
    public void WhenTheDiskCantKeepUp_AddDropsLinesInsteadOfWaiting()
    {
        using ManualResetEventSlim stuck = new();
        KioskLogWriter writer = NewWriter(new() { QueueCapacity = 5 }, prepare: path =>
        {
            stuck.Wait();
            Directory.CreateDirectory(path);
        });

        for (int i = 0; i < 50; i++)
        {
            writer.Add(Now, "Information", "Test", $"line {i}");
        }

        Assert.IsTrue(writer.Lost >= 40);
        stuck.Set();
        writer.Complete(TimeSpan.FromSeconds(10));
    }

    [TestMethod]
    public void AnEmptyKiosk_HasNothingToFind()
    {
        KioskLogPageDTO page = Search(new() { Before = "nonsense" });

        Assert.IsEmpty(page.Lines);
        Assert.IsNull(page.KeptSinceUtc);
    }
}
