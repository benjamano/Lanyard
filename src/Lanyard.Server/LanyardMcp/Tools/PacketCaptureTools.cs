using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Shared.DTO;
using Lanyard.Shared.LaserGame.Capture;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record CaptureState(
    Guid KioskId, string Doing, string? Name, string? StartedAt, long Packets, long Dropped, int ProgressPercent, double Speed,
    int WaitingToUpload, string? LastMessage, bool LastMessageIsError);

public record CaptureRecording(
    Guid Id, Guid KioskId, string KioskName, string FileName, string RecordedAt, double Minutes, long Packets, long Dropped, int Games, bool Complete, string? Note, string? RecordedBy);

public record CaptureOverview(CaptureState? State, List<CaptureRecording> Recordings);

// The Packet capture dialog on the Kiosks page: Admin only.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class PacketCaptureTools(IPacketCaptureService captures, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_captures_list", Title = "Laser tag recordings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Recordings of laser tag games' network traffic, newest first (up to 200), and what a kiosk is recording or replaying now.")]
    public async Task<CaptureOverview> ListAsync([Description("Leave out for just the recordings.")] Guid? kioskId = null)
    {
        CaptureState? state = null;

        if (kioskId is Guid id)
        {
            await kiosks.RequireAsync(id);
            state = AgentCaller.Unwrap(await captures.GetStateAsync(id)) is PacketCaptureStateDTO now ? Describe(id, now) : null;
        }

        return new CaptureOverview(state, [.. AgentCaller.Unwrap(await captures.GetRecordingsAsync()).Select(x => new CaptureRecording(
            x.Id, x.ClientId, x.ClientName, x.FileName, AgentKiosks.Local(x.RecordedAtUtc), Math.Round(x.Duration.TotalMinutes, 1),
            x.PacketCount, x.DroppedCount, x.GameCount, x.IsComplete, x.Note, x.RecordedByName))]);
    }

    [McpServerTool(Name = "lanyard_captures_record", Title = "Record laser tag traffic", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Starts recording what the laser tag control box sends to a kiosk. Games carry on as normal.")]
    public async Task<CaptureState> RecordAsync(
        Guid kioskId,
        [Description("NextGame records the next whole game and stops. UntilStopped records until lanyard_captures_stop.")] string mode = nameof(LaserCaptureStopMode.NextGame),
        [Description("Stops by itself after this long, up to 120.")] int maxMinutes = PacketCaptureRules.DefaultMaxMinutes,
        [Description("Up to 200 characters.")] string? note = null)
    {
        await kiosks.RequireAsync(kioskId);

        if (maxMinutes is < 1 or > PacketCaptureRules.LongestMaxMinutes)
        {
            throw new McpException($"maxMinutes must be from 1 to {PacketCaptureRules.LongestMaxMinutes}.");
        }

        if (note is { Length: > StartPacketRecordingRequestDTO.MaxNoteLength })
        {
            throw new McpException($"Keep the note to {StartPacketRecordingRequestDTO.MaxNoteLength} characters.");
        }

        return Describe(kioskId, AgentCaller.Unwrap(await captures.StartRecordingAsync(kioskId, new StartPacketRecordingRequestDTO
        {
            Mode = AgentCaller.ParseEnum<LaserCaptureStopMode>(mode, nameof(mode)),
            MaxMinutes = maxMinutes,
            Note = note
        })));
    }

    [McpServerTool(Name = "lanyard_captures_replay", Title = "Replay a laser tag recording", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Plays a recording back on a kiosk as if the game were happening: its scoreboards in the venue show the recorded game, marked as a replay. "
        + "It isn't saved as a game. Don't replay while people are playing.")]
    public async Task<CaptureState> ReplayAsync(
        Guid kioskId,
        Guid recordingId,
        [Description("1, 2, 5 or 10 times normal speed.")] double speed = 1,
        [Description("Also runs the automations a real game would, which can change the venue's lights, music and screens.")] bool runAutomation = false)
    {
        await kiosks.RequireAsync(kioskId);

        if (!PacketCaptureRules.IsAllowedSpeed(speed))
        {
            throw new McpException($"speed must be one of: {string.Join(", ", PacketCaptureRules.ReplaySpeeds)}.");
        }

        return Describe(kioskId, AgentCaller.Unwrap(await captures.StartReplayAsync(kioskId, recordingId, speed, runAutomation)));
    }

    [McpServerTool(Name = "lanyard_captures_stop", Title = "Stop recording or replaying", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops the recording or replay on a kiosk. What was recorded so far is kept. After a replay finishes, this clears its final scores off the scoreboards.")]
    public async Task<CaptureState> StopAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);
        PacketCaptureStateDTO? now = AgentCaller.Unwrap(await captures.GetStateAsync(kioskId));

        return now?.Mode switch
        {
            PacketCaptureMode.Recording => Describe(kioskId, AgentCaller.Unwrap(await captures.StopRecordingAsync(kioskId))),
            PacketCaptureMode.Downloading or PacketCaptureMode.Replaying or PacketCaptureMode.ReplayFinished => Describe(kioskId, AgentCaller.Unwrap(await captures.StopReplayAsync(kioskId))),
            _ => throw new McpException("The kiosk isn't recording or replaying anything.")
        };
    }

    [McpServerTool(Name = "lanyard_captures_delete", Title = "Delete a laser tag recording", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a recording.")]
    public async Task<RemovedItem> DeleteAsync(Guid recordingId)
    {
        AgentCaller.Unwrap(await captures.DeleteRecordingAsync(recordingId));

        return new RemovedItem(recordingId, "Deleted.");
    }

    private static CaptureState Describe(Guid kioskId, PacketCaptureStateDTO x) => new(
        kioskId, x.Mode.ToString(), x.Name, AgentKiosks.Local(x.StartedUtc), x.Packets, x.Dropped, x.ProgressPercent, x.Speed, x.PendingUploads, x.LastMessage, x.LastMessageIsError);
}
