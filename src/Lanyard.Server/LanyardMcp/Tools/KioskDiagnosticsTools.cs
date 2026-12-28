using System.ComponentModel;
using System.Globalization;
using System.Security.Claims;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Diagnostics;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Kiosk;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record KioskLogLine(string Time, string Level, string Category, string Message);

public record KioskLog(Guid KioskId, string FetchedAt, string FetchedBy, string? Version, bool OlderLinesLeftOut, List<KioskLogLine> Lines)
{
    // Only set for a search of what the kiosk keeps on its disk.
    public string? OlderLinesBefore { get; init; }
    public string? KeptSince { get; init; }

    // Set when the kiosk is failing to save its log, usually because its disk is full.
    public long? LinesNotSaved { get; init; }
}

public record SelfTestCheck(string Group, string Check, string Outcome, string? Detail, string? Hint);

public record SelfTestRun(Guid Id, string StartedAt, string? RunBy, string Status, string? Error, string? Version, bool Nightly, List<string>? Tested, List<SelfTestCheck> Checks);

public record KioskHappening(string Time, string? Until, string Kind, string What, string? Detail, bool Problem);

public record KioskHistory(Guid KioskId, string From, string Until, string? KeptSince, bool OlderLeftOut, List<KioskHappening> Happened);

// The Diagnostics and Self-test dialogs on the Kiosks page, and who signed in on a kiosk: Admin only.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class KioskDiagnosticsTools(
    IClientDiagnosticsService diagnostics, IKioskSelfTestService selfTest, IKioskSignInLogService signIns, IKioskTimelineService timelines, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_kiosks_log", Title = "Read a kiosk's log", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A kiosk's log, oldest line first. With only the kiosk's id, it's the latest lines since the kiosk last started. "
        + "With any of from, until, errorsOnly, contains, take or before, it searches the log the kiosk keeps on its own disk for about 14 days, "
        + "including from before a restart or crash, and gives the newest lines that match; that needs kiosk version 1.0.57 or newer. "
        + "The kiosk must be connected, unless you only want the copy fetched last. Shows and clips are named by id only. "
        + "linesNotSaved means the kiosk is failing to save its log, usually because its disk is full.")]
    public async Task<KioskLog> LogAsync(
        Guid kioskId, ClaimsPrincipal user,
        [Description("Give the copy someone fetched a short while ago instead of asking the kiosk again. Can't be searched.")] bool lastFetched = false,
        [Description("Venue time, like 2027-01-31 14:30.")] string? from = null,
        [Description("Venue time, like 2027-01-31 15:00. Includes that whole minute.")] string? until = null,
        [Description("Only errors and crashes. That leaves out warnings, which are often the first sign of a problem.")] bool errorsOnly = false,
        [Description("Only lines with this word or phrase in them.")] string? contains = null,
        [Description("How many lines, 1 to 500. A search gives 200 unless you say.")] int? take = null,
        [Description("For the lines before the last answer's: its olderLinesBefore, with everything else the same.")] string? before = null)
    {
        await kiosks.RequireAsync(kioskId);

        if (from is not null || until is not null || errorsOnly || contains is not null || take is not null || before is not null)
        {
            return lastFetched
                ? throw new McpException("lastFetched can't be searched. Leave it out, or leave out everything but kioskId.")
                : await SearchLogAsync(kioskId, RequestedBy(user), from, until, errorsOnly, contains, take, before);
        }

        ClientLogTailCapture capture = lastFetched
            ? AgentCaller.Unwrap(await diagnostics.GetLatestLogTailAsync(kioskId)) ?? throw new McpException("Nobody has fetched the log lately.")
            : AgentCaller.Unwrap(await diagnostics.RequestLogTailAsync(kioskId, RequestedBy(user)));

        return new KioskLog(kioskId, AgentKiosks.Local(capture.ReceivedAtUtc), capture.RequestedBy, capture.LogTail.ClientVersion, capture.LogTail.Truncated, Lines(capture.LogTail.Lines));
    }

    private async Task<KioskLog> SearchLogAsync(
        Guid kioskId, string requestedBy, string? from, string? until, bool errorsOnly, string? contains, int? take, string? before)
    {
        if (before is not null && !KioskLogReader.IsPlace(before))
        {
            throw new McpException("before must be the olderLinesBefore from an earlier answer.");
        }

        DateTime? fromUtc = from is null ? null : AgentKiosks.MinuteUtc(from, nameof(from));
        DateTime? untilUtc = until is null ? null : AgentKiosks.EndOfMinuteUtc(until);

        if (fromUtc > untilUtc)
        {
            throw new McpException("from must be before until.");
        }

        KioskLogPageDTO page = AgentCaller.Unwrap(await diagnostics.SearchLogAsync(kioskId, new KioskLogSearchDTO
        {
            FromUtc = fromUtc,
            ToUtc = untilUtc,
            MinimumLevel = errorsOnly ? "Error" : null,
            Contains = contains,
            Before = before,
            MaxLines = Math.Clamp(take ?? KioskLogReader.DefaultLines, 1, KioskLogReader.MaxLines)
        }, requestedBy));

        return new KioskLog(kioskId, AgentKiosks.Local(DateTime.UtcNow), requestedBy, page.ClientVersion, page.Before is not null, Lines(page.Lines))
        {
            OlderLinesBefore = page.Before,
            KeptSince = AgentKiosks.Local(page.KeptSinceUtc),
            LinesNotSaved = page.LinesNotSaved > 0 ? page.LinesNotSaved : null
        };
    }

    private static List<KioskLogLine> Lines(IEnumerable<ClientLogLineDTO> lines) =>
        [.. lines.Select(x => new KioskLogLine(AgentKiosks.LocalToTheSecond(x.TimestampUtc), x.Level, x.Category, x.Message))];

    private const int MaxHappenings = 300;

    [McpServerTool(Name = "lanyard_kiosks_timeline", Title = "What happened to a kiosk", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What happened to a kiosk, oldest first: restarts and crashes, going offline and coming back, updates, camera drops, screen changes, "
        + "laser games, alerts and self-tests. Kept for 90 days, and works while the kiosk is offline. Start here when something went wrong, then use "
        + "lanyard_kiosks_log or lanyard_captures_games for the same time to see why. Give around for one moment, or from and until for a period; "
        + "with none of them it's the last 24 hours. ServerRestarted means Lanyard itself restarted, not the kiosk.")]
    public async Task<KioskHistory> TimelineAsync(
        Guid kioskId,
        [Description("Venue time, like 2027-01-31 14:30. Gives half an hour either side. Leave out from and until.")] string? around = null,
        [Description("Venue time, like 2027-01-31 14:00. Without until, it runs for a day.")] string? from = null,
        [Description("Venue time, like 2027-01-31 18:00. No more than 7 days after from. Without from, it's the day up to then.")] string? until = null,
        [Description("Only what may need looking into.")] bool problemsOnly = false)
    {
        await kiosks.RequireAsync(kioskId);

        if (around is not null && (from is not null || until is not null))
        {
            throw new McpException("Give around, or from and until, not both.");
        }

        DateTime? fromUtc = from is null ? null : AgentKiosks.MinuteUtc(from, nameof(from));
        DateTime? untilUtc = until is null ? null : AgentKiosks.EndOfMinuteUtc(until);

        if (around is not null)
        {
            DateTime moment = AgentKiosks.MinuteUtc(around, nameof(around));
            (fromUtc, untilUtc) = (moment.AddMinutes(-30), moment.AddMinutes(30));
        }

        DateTime end = untilUtc ?? fromUtc?.AddDays(1) ?? DateTime.UtcNow;
        DateTime start = fromUtc ?? end.AddDays(-1);

        KioskTimeline timeline = AgentCaller.Unwrap(await timelines.GetAsync(kioskId, start, end, problemsOnly));

        return new KioskHistory(
            kioskId, AgentKiosks.Local(start), AgentKiosks.Local(end), AgentKiosks.Local(timeline.KeptSinceUtc), timeline.Entries.Count > MaxHappenings,
            [.. timeline.Entries.TakeLast(MaxHappenings).Select(x => new KioskHappening(
                AgentKiosks.LocalToTheSecond(x.AtUtc), x.UntilUtc is DateTime done ? AgentKiosks.LocalToTheSecond(done) : null, x.Kind.ToString(), x.What, x.Detail, x.IsProblem))]);
    }

    [McpServerTool(Name = "lanyard_kiosks_screenshots", Title = "See a kiosk's screens", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Pictures of what a kiosk's screens show right now. It must be connected, unless you only want the pictures taken last.")]
    public async Task<IEnumerable<ContentBlock>> ScreenshotsAsync(
        Guid kioskId, ClaimsPrincipal user,
        [Description("Give the pictures someone took a short while ago instead of asking the kiosk again.")] bool lastTaken = false)
    {
        await kiosks.RequireAsync(kioskId);

        ClientScreenshotCapture capture = lastTaken
            ? AgentCaller.Unwrap(await diagnostics.GetLatestScreenshotsAsync(kioskId)) ?? throw new McpException("Nobody has taken any pictures lately.")
            : AgentCaller.Unwrap(await diagnostics.RequestScreenshotsAsync(kioskId, RequestedBy(user)));

        List<ContentBlock> content = [new TextContentBlock { Text = $"Taken {AgentKiosks.Local(capture.ReceivedAtUtc)} for {capture.RequestedBy}. {capture.Screens.Count} on screen." }];

        foreach (ClientScreenSnapshot screen in capture.Screens)
        {
            string where = screen.DisplayIndex < 0 ? "A screen" : $"Display {screen.DisplayIndex} ({DisplayIdentifyRules.ScreenTitle(screen.DisplayIndex)})";
            string what = $"{where}, showing {screen.ProgramName ?? "something that isn't a show any more"}{(screen.IsOffline ? ", from its offline copy" : string.Empty)}";

            content.Add(new TextContentBlock { Text = screen.ImageJpeg is null ? $"{what}. No picture: {screen.Error}" : $"{what}:" });

            if (screen.ImageJpeg is byte[] jpeg)
            {
                content.Add(ImageContentBlock.FromBytes(jpeg, "image/jpeg"));
            }
        }

        return content;
    }

    [McpServerTool(Name = "lanyard_kiosks_self_test", Title = "Test a kiosk", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Tests parts of a kiosk now. It can take a couple of minutes. The kiosk must be connected and up to date. To test it every night, see lanyard_kiosks_update.")]
    public async Task<SelfTestRun> SelfTestAsync(
        Guid kioskId,
        [Description("Any of Speakers, Lights, LaserTag, Shows, Screens, Camera, Beep and Flash. Beep plays a short beep, unless music is on, and needs Speakers. "
            + "Flash turns every light to full for one second and needs Lights. Don't use Beep or Flash while the venue is in use unless you've been told to.")] List<string> parts)
    {
        await kiosks.RequireAsync(kioskId);

        return Describe(AgentCaller.Unwrap(await selfTest.RunAsync(kioskId, AgentKiosks.SelfTestPartsOf(parts))));
    }

    [McpServerTool(Name = "lanyard_kiosks_self_test_history", Title = "Past kiosk tests", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A kiosk's last self-tests, newest first, with nightly ones that were skipped and why. Kept for 90 days.")]
    public async Task<List<SelfTestRun>> SelfTestHistoryAsync(Guid kioskId, [Description("1 to 50")] int take = 10)
    {
        await kiosks.RequireAsync(kioskId);

        return [.. AgentCaller.Unwrap(await selfTest.GetHistoryAsync(kioskId, Math.Clamp(take, 1, 50))).Select(Describe)];
    }

    [McpServerTool(Name = "lanyard_kiosks_sign_ins", Title = "Who signed in on a kiosk", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Who is signed in on a kiosk's own screens now, and who signed in and what was done there lately, newest first. Kept for 90 days. "
        + "Turn staff sign-in on with lanyard_kiosks_update.")]
    public async Task<KioskPeople> SignInsAsync(Guid kioskId, [Description("1 to 200")] int take = 50,
        [Description("Only up to this minute, like 2027-01-31 14:30. For older entries, give the time of the last one you have; entries from that minute come again.")] string? until = null)
    {
        await kiosks.RequireAsync(kioskId);

        KioskSignInLog log = AgentCaller.Unwrap(await signIns.GetAsync(kioskId, take, until is null ? null : AgentKiosks.EndOfMinuteUtc(until)));

        return new KioskPeople(
            [.. log.SignedIn.Select(x => new KioskPersonSignedIn(x.SignInId, x.Screen.DisplayIndex, x.DisplayName, x.Method.ToString(), AgentKiosks.Local(x.StartedAtUtc)))],
            [.. log.Recent.Select(x => new KioskActivityEntry(AgentKiosks.Local(x.AtUtc), x.DisplayIndex, x.Name, x.What))],
            log.HasMore);
    }

    [McpServerTool(Name = "lanyard_kiosks_sign_out", Title = "Sign someone out of a kiosk", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Signs somebody out of a kiosk's own screen, straight away. They can sign in again. For the sign-in's id, see lanyard_kiosks_sign_ins.")]
    public async Task<KioskPeople> SignOutAsync(Guid kioskId, Guid signInId)
    {
        await kiosks.RequireAsync(kioskId);

        if (AgentCaller.Unwrap(await signIns.GetAsync(kioskId, 1)).SignedIn.All(x => x.SignInId != signInId))
        {
            throw new McpException("Nobody is signed in with that id. See lanyard_kiosks_sign_ins.");
        }

        AgentCaller.Unwrap(await signIns.SignOutAsync(kioskId, signInId));

        return await SignInsAsync(kioskId);
    }

    private static string RequestedBy(ClaimsPrincipal user) => user.Identity?.Name ?? "An Admin";

    private static SelfTestRun Describe(KioskSelfTestRunView x) => new(
        x.Id, AgentKiosks.Local(x.RequestedAtUtc), x.RequestedByName, x.Status.ToString(), x.Error, x.ClientVersion, x.IsNightly, AgentKiosks.Names(x.Parts),
        [.. x.Groups.SelectMany(g => g.Checks.Select(c => new SelfTestCheck(g.Title, c.Title, c.Outcome.ToString(), c.Detail, c.Hint)))]);
}
