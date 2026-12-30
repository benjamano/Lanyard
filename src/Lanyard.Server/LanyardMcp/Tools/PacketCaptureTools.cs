using System.ComponentModel;
using System.Security.Claims;
using Lanyard.Application.Services;
using Lanyard.Shared.DTO;
using Lanyard.Shared.LaserGame;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.History;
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

public record RecordedGame(string GameId, string StartedAt, string? EndedAt, long? Packets, long? NotRecognised, long? Dropped);

public record RecordedGames(string? KeptSince, bool MoreBefore, string? Problem, List<RecordedGame> Games);

public record GamePacket(int Number, double Seconds, string Kind, bool Recognised, Dictionary<string, string> Fields, string Text, string Hex, bool LettersHidden);

public record GamePackets(string GameId, string StartedAt, int? NextAfter, List<GamePacket> Packets);

// The Packet capture dialog on the Kiosks page, and the games a kiosk keeps by itself: Admin only.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class PacketCaptureTools(IPacketCaptureService captures, IClientDiagnosticsService diagnostics, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_captures_list", Title = "Laser tag recordings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Recordings people made of laser tag games' network traffic, newest first (up to 200), and what a kiosk is recording or replaying now. "
        + "For the games a kiosk records by itself, see lanyard_captures_games.")]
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

    [McpServerTool(Name = "lanyard_captures_games", Title = "Laser games a kiosk recorded by itself", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A kiosk that reads the laser tag system records every game by itself and keeps it on its own disk for about 14 days. This lists them, newest first. "
        + "Replays aren't in it. No endedAt means the end wasn't recorded: the game is still on, the kiosk stopped or its disk filled up, nothing was heard for 5 minutes, or the recording got too big and carries on in the next one. The kiosk must be connected, and needs version 1.0.57 or newer.")]
    public async Task<RecordedGames> GamesAsync(
        Guid kioskId, ClaimsPrincipal user,
        [Description("Only games that started at or after this venue time, like 2027-01-31 14:30.")] string? from = null,
        [Description("Only games that started by this venue time. Includes that whole minute.")] string? until = null,
        [Description("How many games, 1 to 200.")] int take = LaserGameHistoryReader.DefaultGames)
    {
        await kiosks.RequireAsync(kioskId);

        DateTime? fromUtc = from is null ? null : AgentKiosks.MinuteUtc(from, nameof(from));
        DateTime? untilUtc = until is null ? null : AgentKiosks.EndOfMinuteUtc(until);

        if (fromUtc > untilUtc)
        {
            throw new McpException("from must be before until.");
        }

        LaserGameListDTO list = AgentCaller.Unwrap(await diagnostics.GetRecordedLaserGamesAsync(
            kioskId, new LaserGameSearchDTO { FromUtc = fromUtc, ToUtc = untilUtc, MaxGames = Math.Clamp(take, 1, LaserGameHistoryReader.MaxGames) }, RequestedBy(user)));

        return new RecordedGames(AgentKiosks.Local(list.KeptSinceUtc), list.More, list.Problem, [.. list.Games.Select(x => new RecordedGame(
            x.Id, AgentKiosks.LocalToTheSecond(x.StartedUtc), x.EndedUtc is DateTime ended ? AgentKiosks.LocalToTheSecond(ended) : null, x.Packets, x.Unrecognised, x.Dropped))]);
    }

    [McpServerTool(Name = "lanyard_captures_packets", Title = "Read a laser game's packets", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What the laser tag control box sent during one game a kiosk recorded by itself, in order: when, what Lanyard understood, and the bytes. "
        + "Guns are numbers. Letters are replaced with x before a packet is kept, in case they're names, and lettersHidden marks those packets; the length is unchanged. "
        + "If the letters matter, record a game by hand with lanyard_captures_record, which keeps them.")]
    public async Task<GamePackets> PacketsAsync(
        Guid kioskId, ClaimsPrincipal user,
        [Description("A gameId from lanyard_captures_games.")] string gameId,
        [Description("Only packets Lanyard couldn't make sense of.")] bool notRecognisedOnly = false,
        [Description("Only from this many seconds after the game started. Can be negative: about 30 seconds before the game are kept too.")] double? fromSeconds = null,
        [Description("Only up to this many seconds after the game started.")] double? untilSeconds = null,
        [Description("For the next page: nextAfter from the last answer, with everything else the same.")] int after = 0,
        [Description("How many packets, 1 to 500.")] int take = LaserGameHistoryReader.DefaultPackets)
    {
        await kiosks.RequireAsync(kioskId);

        if (!LaserGameFiles.TryParseId(gameId, out _))
        {
            throw new McpException("gameId must be one from lanyard_captures_games.");
        }

        LaserPacketPageDTO page = AgentCaller.Unwrap(await diagnostics.GetLaserPacketsAsync(kioskId, new LaserPacketSearchDTO
        {
            GameId = gameId,
            UnrecognisedOnly = notRecognisedOnly,
            FromSeconds = fromSeconds,
            ToSeconds = untilSeconds,
            After = Math.Max(0, after),
            MaxPackets = Math.Clamp(take, 1, LaserGameHistoryReader.MaxPackets)
        }, RequestedBy(user)));

        return new GamePackets(gameId, AgentKiosks.LocalToTheSecond(page.StartedUtc), page.After, [.. page.Packets.Select(Describe)]);
    }

    private static GamePacket Describe(RecordedLaserPacketDTO x)
    {
        LaserPacketDescription means = LaserPacketDescriber.Describe(x.Payload);

        return new GamePacket(x.Number, x.OffsetMs / 1000d, means.Kind, means.Recognised, new Dictionary<string, string>(means.Fields),
            LaserPacketDescriber.Text(x.Payload), Convert.ToHexStringLower(x.Payload), x.Masked);
    }

    private static string RequestedBy(ClaimsPrincipal user) => user.Identity?.Name ?? "An Admin";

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
