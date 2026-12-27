using System.ComponentModel;
using System.Globalization;
using System.Security.Claims;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Kiosk;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record KioskLogLine(string Time, string Level, string Category, string Message);

public record KioskLog(Guid KioskId, string FetchedAt, string FetchedBy, string? Version, bool OlderLinesLeftOut, List<KioskLogLine> Lines);

public record SelfTestCheck(string Group, string Check, string Outcome, string? Detail, string? Hint);

public record SelfTestRun(Guid Id, string StartedAt, string? RunBy, string Status, string? Error, string? Version, bool FlashedLights, List<SelfTestCheck> Checks);

// The Diagnostics and Self-test dialogs on the Kiosks page, and who signed in on a kiosk: Admin only.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class KioskDiagnosticsTools(
    IClientDiagnosticsService diagnostics, IKioskSelfTestService selfTest, IKioskSignInLogService signIns, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_kiosks_log", Title = "Read a kiosk's log", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The latest lines of a kiosk's log, oldest first. It must be connected, unless you only want the copy fetched last.")]
    public async Task<KioskLog> LogAsync(
        Guid kioskId, ClaimsPrincipal user,
        [Description("Give the copy someone fetched a short while ago instead of asking the kiosk again.")] bool lastFetched = false)
    {
        await kiosks.RequireAsync(kioskId);

        ClientLogTailCapture capture = lastFetched
            ? AgentCaller.Unwrap(await diagnostics.GetLatestLogTailAsync(kioskId)) ?? throw new McpException("Nobody has fetched the log lately.")
            : AgentCaller.Unwrap(await diagnostics.RequestLogTailAsync(kioskId, RequestedBy(user)));

        return new KioskLog(kioskId, AgentKiosks.Local(capture.ReceivedAtUtc), capture.RequestedBy, capture.LogTail.ClientVersion, capture.LogTail.Truncated,
            [.. capture.LogTail.Lines.Select(x => new KioskLogLine(RotaTime.ToVenueLocal(x.TimestampUtc).ToString("yyyy-MM-dd HH:mm:ss"), x.Level, x.Category, x.Message))]);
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
    [Description("Runs a kiosk's self-test: screens, sound, lights, laser tag, network. In the venue a short beep plays unless music is playing. It can take up to a minute.")]
    public async Task<SelfTestRun> SelfTestAsync(
        Guid kioskId,
        [Description("Also turns every light to full for one second. Don't do this while the venue is in use unless you've been told to.")] bool flashLights = false)
    {
        await kiosks.RequireAsync(kioskId);

        return Describe(AgentCaller.Unwrap(await selfTest.RunAsync(kioskId, flashLights)));
    }

    [McpServerTool(Name = "lanyard_kiosks_self_test_history", Title = "Past kiosk tests", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A kiosk's last self-tests, newest first.")]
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

        KioskSignInLog log = AgentCaller.Unwrap(await signIns.GetAsync(kioskId, take, until is null ? null : EndOfMinuteUtc(until)));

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

    private static DateTime EndOfMinuteUtc(string value)
    {
        if (!DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime local))
        {
            throw new McpException("until must be a date and time like 2027-01-31 14:30.");
        }

        return RotaTime.ToUtc(DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local)).AddMinutes(1).AddTicks(-1);
    }

    private static string RequestedBy(ClaimsPrincipal user) => user.Identity?.Name ?? "An Admin";

    private static SelfTestRun Describe(KioskSelfTestRunView x) => new(
        x.Id, AgentKiosks.Local(x.RequestedAtUtc), x.RequestedByName, x.Status.ToString(), x.Error, x.ClientVersion, x.FlashRequested,
        [.. x.Groups.SelectMany(g => g.Checks.Select(c => new SelfTestCheck(g.Title, c.Title, c.Outcome.ToString(), c.Detail, c.Hint)))]);
}
