using System.Diagnostics;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.AudioClips;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// An opening time announcement in a school holiday, on a day that's marked closed until after it was due.
// Term time opens at another time of day, so hearing it at all means the holiday hours were used, and
// only the closed day can be what kept it quiet.
[TestClass]
[TestCategory(Category)]
public class OpeningHoursScenario : VirtualKioskScenario
{
    private const int Ipswich = ApplicationDbContext.SeedIpswichLocationId;

    // The server looks for announcements every 30 seconds, and plays one up to two minutes late.
    private static readonly TimeSpan LongEnoughToHaveStarted = TimeSpan.FromSeconds(40);

    [TestMethod(DisplayName = "Stays quiet on a day marked closed, and announces opening time in the holiday hours")]
    public Task Announcement() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        TimeSpan length = TimeSpan.FromSeconds(5);
        Guid clipId = await AddClipAsync(TestSongs.Create(Path.Combine(Folder, "clips"), TestSongs.HighTone, length));

        // The next whole minute with time to set everything up first.
        DateTime opensUtc = DateTime.UtcNow.AddMinutes(2);
        opensUtc = opensUtc.AddTicks(-(opensUtc.Ticks % TimeSpan.TicksPerMinute));
        DateTime opens = RotaTime.ToVenueLocal(opensUtc);

        if (RotaTime.LocalDate(DateTime.UtcNow) != DateOnly.FromDateTime(opens.AddMinutes(10)))
        {
            Assert.Inconclusive("Too close to midnight for today's opening hours.");
        }

        await SetHoursAsync(termTime: opens.AddHours(12), holidays: opens);
        await ChangeAsync(async db =>
        {
            db.RotaHolidays.AddRange(Today(RotaHolidayKind.SchoolHoliday), Today(RotaHolidayKind.Closed));
            Client client = await db.Clients.SingleAsync(x => x.Id == clientId);
            client.LocationId = Ipswich;

            // This kiosk app wasn't installed, so it can't tell the server its version, and wouldn't be sent clips.
            client.ReportedClientVersion = AudioClipFormats.MinimumClientVersion;
            db.AudioClipSchedules.Add(new AudioClipSchedule
            {
                Id = Guid.NewGuid(),
                CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId,
                LocationId = Ipswich,
                AudioClipId = clipId,
                Name = "We're open",
                Anchor = AudioClipScheduleAnchor.AfterOpening,
                DaysOfWeek = "0,1,2,3,4,5,6",
                CreateDate = DateTime.UtcNow
            });
        });

        using SoundRecorder recorder = SoundRecorder.Start();
        Stopwatch listening = Stopwatch.StartNew();
        await WaitUntilTimeAsync(opensUtc + LongEnoughToHaveStarted);

        TimeSpan reopened = listening.Elapsed;
        await ChangeAsync(async db =>
            (await db.RotaHolidays.SingleAsync(x => x.LocationId == Ipswich && x.Kind == RotaHolidayKind.Closed)).IsActive = false);

        await WaitUntilAsync("the kiosk to say it played the announcement", TimeSpan.FromSeconds(75), async () =>
        {
            await using ApplicationDbContext db = await Server.OpenDatabaseAsync();
            return await db.AudioClipPlays.AnyAsync(x => x.ClientId == clientId && x.Status == AudioClipPlayStatus.Finished);
        });

        SoundRecording recording = StopListening(recorder);
        SoundStretch[] heard = [.. recording.Stretches(TestSongs.LowTone, TestSongs.HighTone).Where(x => x.Tone is not null)];
        string butHeard = $"but this was heard: {recording.Describe(TestSongs.LowTone, TestSongs.HighTone)}";
        Note($"The day stopped being closed {reopened.TotalSeconds:0} seconds into the recording.");

        Assert.HasCount(1, heard, $"The announcement should have played once, {butHeard}");
        Assert.AreEqual(TestSongs.HighTone, heard[0].Tone);
        Assert.IsGreaterThan(reopened.TotalSeconds - 2, heard[0].Start.TotalSeconds, $"Nothing should have played while the day was marked closed, {butHeard}");
        Assert.AreEqual(length.TotalSeconds, heard[0].Length.TotalSeconds, 0.5, $"The announcement should have played right through, {butHeard}");
    });

    private Task<Guid> AddClipAsync(string path) =>
        Server.AsAdminAsync(async services =>
        {
            await using FileStream file = File.OpenRead(path);
            FormFile form = new(file, 0, file.Length, "file", Path.GetFileName(path)) { Headers = new HeaderDictionary(), ContentType = "audio/mpeg" };
            LocationScope scope = new(IsAdmin: true, Ipswich, ApplicationDbContext.SeedPlay2DayCompanyId, "Ipswich");

            return Require(await services.GetRequiredService<IAudioClipService>()
                .UploadAsync(scope, form, new AudioClipDetails("We're open", Ipswich), ApplicationDbContext.SeedAdminUserId), "Adding the announcement").Id;
        });

    private Task SetHoursAsync(DateTime termTime, DateTime holidays) =>
        Server.AsAdminAsync(async services => Require(await services.GetRequiredService<ILocationOpeningHoursService>()
            .SaveOpeningHoursAsync(Ipswich, EveryDayFrom(termTime), EveryDayFrom(holidays)), "Saving the opening hours"));

    private static List<OpeningHoursWindow> EveryDayFrom(DateTime time)
    {
        TimeOnly opens = TimeOnly.FromDateTime(time);

        return [.. Enum.GetValues<DayOfWeek>().Select(day => new OpeningHoursWindow(day, opens, opens.AddHours(1)))];
    }

    private static RotaHoliday Today(RotaHolidayKind kind)
    {
        DateOnly today = RotaTime.LocalDate(DateTime.UtcNow);

        return new RotaHoliday
        {
            Id = Guid.NewGuid(),
            CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId,
            LocationId = Ipswich,
            Name = "Virtual kiosk",
            Kind = kind,
            StartDate = today,
            EndDate = today,
            CreateDate = DateTime.UtcNow
        };
    }
}
