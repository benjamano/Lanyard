using System.ComponentModel;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services;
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

// The Diagnostics and Self-test dialogs on the Kiosks page: Admin only.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class KioskDiagnosticsTools(
    IClientDiagnosticsService diagnostics, IKioskSelfTestService selfTest, ISecurityService security, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_kiosks_log", Title = "Read a kiosk's log", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The latest lines of a kiosk's log, oldest first. It must be connected, unless you only want the copy fetched last.")]
    public async Task<KioskLog> LogAsync(
        Guid kioskId,
        [Description("Give the copy someone fetched a short while ago instead of asking the kiosk again.")] bool lastFetched = false)
    {
        await kiosks.RequireAsync(kioskId);

        ClientLogTailCapture capture = lastFetched
            ? AgentCaller.Unwrap(await diagnostics.GetLatestLogTailAsync(kioskId)) ?? throw new McpException("Nobody has fetched the log lately.")
            : AgentCaller.Unwrap(await diagnostics.RequestLogTailAsync(kioskId, await RequestedByAsync()));

        return new KioskLog(kioskId, AgentKiosks.Local(capture.ReceivedAtUtc), capture.RequestedBy, capture.LogTail.ClientVersion, capture.LogTail.Truncated,
            [.. capture.LogTail.Lines.Select(x => new KioskLogLine(RotaTime.ToVenueLocal(x.TimestampUtc).ToString("yyyy-MM-dd HH:mm:ss"), x.Level, x.Category, x.Message))]);
    }

    [McpServerTool(Name = "lanyard_kiosks_screenshots", Title = "See a kiosk's screens", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Pictures of what a kiosk's screens show right now. It must be connected, unless you only want the pictures taken last.")]
    public async Task<IEnumerable<ContentBlock>> ScreenshotsAsync(
        Guid kioskId,
        [Description("Give the pictures someone took a short while ago instead of asking the kiosk again.")] bool lastTaken = false)
    {
        await kiosks.RequireAsync(kioskId);

        ClientScreenshotCapture capture = lastTaken
            ? AgentCaller.Unwrap(await diagnostics.GetLatestScreenshotsAsync(kioskId)) ?? throw new McpException("Nobody has taken any pictures lately.")
            : AgentCaller.Unwrap(await diagnostics.RequestScreenshotsAsync(kioskId, await RequestedByAsync()));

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

    private async Task<string> RequestedByAsync() => await security.GetCurrentUserName() ?? "An Admin";

    private static SelfTestRun Describe(KioskSelfTestRunView x) => new(
        x.Id, AgentKiosks.Local(x.RequestedAtUtc), x.RequestedByName, x.Status.ToString(), x.Error, x.ClientVersion, x.FlashRequested,
        [.. x.Groups.SelectMany(g => g.Checks.Select(c => new SelfTestCheck(g.Title, c.Title, c.Outcome.ToString(), c.Detail, c.Hint)))]);
}
