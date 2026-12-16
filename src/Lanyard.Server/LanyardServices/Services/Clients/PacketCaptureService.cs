using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

/// <summary>A recording as the Clients page lists it.</summary>
public sealed record PacketRecordingView
{
    public Guid Id { get; init; }
    public Guid ClientId { get; init; }
    public string ClientName { get; init; } = string.Empty;
    public Guid FileId { get; init; }
    public string FileName { get; init; } = string.Empty;
    public DateTime RecordedAtUtc { get; init; }
    public TimeSpan Duration { get; init; }
    public long PacketCount { get; init; }
    public long DroppedCount { get; init; }
    public int GameCount { get; init; }
    public bool IsComplete { get; init; }
    public string? Note { get; init; }
    public string? RecordedByName { get; init; }
}

public interface IPacketCaptureService
{
    Task<Result<PacketCaptureStateDTO>> StartRecordingAsync(Guid clientId, StartPacketRecordingRequestDTO request);
    Task<Result<PacketCaptureStateDTO>> StopRecordingAsync(Guid clientId);

    /// <param name="runAutomation">
    /// Whether the replayed game may fire this kiosk's automation rules (lights, sound, screens).
    /// When it does, every run is logged as a test run.
    /// </param>
    Task<Result<PacketCaptureStateDTO>> StartReplayAsync(Guid clientId, Guid recordingId, double speed, bool runAutomation);
    Task<Result<PacketCaptureStateDTO>> StopReplayAsync(Guid clientId);

    /// <summary>The kiosk's last reported state, or null if it hasn't reported since the server started.</summary>
    Task<Result<PacketCaptureStateDTO?>> GetStateAsync(Guid clientId);

    /// <summary>Every recording in the company, newest first.</summary>
    Task<Result<List<PacketRecordingView>>> GetRecordingsAsync();

    /// <summary>Removes a recording from the list. Its file stays in File Manager.</summary>
    Task<Result<bool>> DeleteRecordingAsync(Guid recordingId);
}

/// <summary>
/// Recording and replaying laser games on a kiosk, for Admins on Manage &gt; Clients. Follows
/// <see cref="DisplayIdentifyService"/>: a client result sent to a kiosk that is connected now,
/// through <see cref="IHubContext{THub}"/> rather than a public hub method, so no kiosk can call it.
/// </summary>
/// <remarks>
/// The Clients page is Admin-only, but this checks again rather than trusting it: a caller with no
/// signed-in user runs as the unfiltered system tenant. Kiosks and recordings are only ever looked
/// up through the tenant-filtered context, so another company's can't be named.
/// </remarks>
public class PacketCaptureService(
    IClientService clientService,
    IHubContext<SignalRControlHub> hubContext,
    IPacketCaptureStore store,
    IDbContextFactory<ApplicationDbContext> contextFactory,
    ITenantContext tenant,
    ISecurityService securityService,
    ILogger<PacketCaptureService> logger) : IPacketCaptureService
{
    // The kiosk answers as soon as it has started or refused; the download and the replay itself
    // happen afterwards and are reported as state.
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(15);

    private const string NotAllowed = "Only an Admin can record or replay laser games.";
    private const string NotFound = "Couldn't find this kiosk.";

    /// <summary>How long to wait for the kiosk. Settable so tests needn't wait.</summary>
    public TimeSpan ReplyTimeout { get; set; } = DefaultReplyTimeout;

    public Task<Result<PacketCaptureStateDTO>> StartRecordingAsync(Guid clientId, StartPacketRecordingRequestDTO request)
    {
        request ??= new StartPacketRecordingRequestDTO();

        StartPacketRecordingRequestDTO sanitised = new()
        {
            Mode = Enum.IsDefined(request.Mode) ? request.Mode : LaserCaptureStopMode.NextGame,
            MaxMinutes = PacketCaptureRules.ClampMaxMinutes(request.MaxMinutes),
            Note = Truncate(request.Note?.Trim(), StartPacketRecordingRequestDTO.MaxNoteLength),
        };

        DateTime requestedUtc = DateTime.UtcNow;

        return SendAsync(clientId, ClientHubMethods.StartPacketRecording, sanitised, "start recording", onAccepted: (client, userId) =>
        {
            store.RememberRecordingRequester(client.Id, userId, requestedUtc);
            return Task.CompletedTask;
        });
    }

    public Task<Result<PacketCaptureStateDTO>> StopRecordingAsync(Guid clientId)
        => SendAsync(clientId, ClientHubMethods.StopPacketRecording, null, "stop recording");

    public async Task<Result<PacketCaptureStateDTO>> StartReplayAsync(Guid clientId, Guid recordingId, double speed, bool runAutomation)
    {
        try
        {
            if (!PacketCaptureRules.IsAllowedSpeed(speed))
            {
                return Result<PacketCaptureStateDTO>.Fail("Pick a replay speed of 1x, 2x, 5x or 10x.");
            }

            if (!await IsAdminAsync())
            {
                return Result<PacketCaptureStateDTO>.Fail(NotAllowed);
            }

            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            PacketRecording? recording = await ctx.PacketRecordings
                .AsNoTracking()
                .TagWith("One saved packet recording with its file, to open it")
                .TagWithCallSite()
                .Include(x => x.File)
                .FirstOrDefaultAsync(x => x.Id == recordingId && x.DeleteDate == null);

            if (recording?.File is not { IsActive: true })
            {
                return Result<PacketCaptureStateDTO>.Fail("That recording isn't available any more. Its file may have been deleted from File Manager.");
            }

            StartPacketReplayRequestDTO request = new()
            {
                RecordingId = recording.Id,
                FileId = recording.FileId,
                Speed = speed,
                Name = recording.Note ?? PacketRecordingUploadService.ToVenueTime(recording.RecordedAtUtc).ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.GetCultureInfo("en-GB")),
            };

            return await SendAsync(clientId, ClientHubMethods.StartPacketReplay, request, "start a replay", onAccepted: (client, userId) =>
            {
                logger.LogInformation("User {UserId} started replaying recording {RecordingId} on client {ClientId} at {Speed}x (automation {Automation})",
                    userId, recording.Id, client.Id, speed, runAutomation ? "on" : "off");

                return Task.CompletedTask;
            },
            // Set before sending: the kiosk's first replayed status can arrive before its reply does.
            beforeSend: async (client, userId) =>
            {
                AutomationRunTag? automation = runAutomation ? new AutomationRunTag(userId, await GetDisplayNameAsync(ctx, userId)) : null;
                store.StartReplaySession(client.Id, automation);
            },
            onRefused: client => store.EndReplaySession(client.Id));
        }
        catch (Exception ex)
        {
            // Only reached before anything was sent; SendAsync undoes its own session on failure.
            logger.LogError(ex, "Error starting a replay of recording {RecordingId} on client {ClientId}", recordingId, clientId);
            return Result<PacketCaptureStateDTO>.Fail($"Couldn't start the replay: {ex.Message}");
        }
    }

    public Task<Result<PacketCaptureStateDTO>> StopReplayAsync(Guid clientId)
        => SendAsync(clientId, ClientHubMethods.StopPacketReplay, null, "stop the replay", onAccepted: (client, _) =>
        {
            store.EndReplaySession(client.Id);
            return Task.CompletedTask;
        });

    public async Task<Result<PacketCaptureStateDTO?>> GetStateAsync(Guid clientId)
    {
        try
        {
            if (!await IsAdminAsync())
            {
                return Result<PacketCaptureStateDTO?>.Fail(NotAllowed);
            }

            Result<Client?> clientResult = await clientService.GetClientFromIdAsync(clientId);

            if (!clientResult.IsSuccess || clientResult.Data == null)
            {
                return Result<PacketCaptureStateDTO?>.Fail(NotFound);
            }

            return Result<PacketCaptureStateDTO?>.Ok(store.GetState(clientId));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error reading the packet capture state of client {ClientId}", clientId);
            return Result<PacketCaptureStateDTO?>.Fail($"Failed to read the kiosk's recording state: {ex.Message}");
        }
    }

    public async Task<Result<List<PacketRecordingView>>> GetRecordingsAsync()
    {
        try
        {
            if (!await IsAdminAsync())
            {
                return Result<List<PacketRecordingView>>.Fail(NotAllowed);
            }

            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            List<PacketRecording> recordings = await ctx.PacketRecordings
                .AsNoTracking()
                .TagWith("Latest 200 saved packet recordings with their kiosk and file, for the recordings list")
                .TagWithCallSite()
                .Include(x => x.Client)
                .Include(x => x.File)
                .Where(x => x.DeleteDate == null && x.File != null && x.File.IsActive)
                .OrderByDescending(x => x.RecordedAtUtc)
                .Take(200)
                .ToListAsync();

            List<string> userIds = recordings.Select(x => x.RecordedByUserId).OfType<string>().Distinct().ToList();

            Dictionary<string, string> names = userIds.Count == 0
                ? []
                : (await ctx.Users
                    .AsNoTracking()
                    .TagWith("Names of the users who made the listed recordings")
                    .TagWithCallSite()
                    .Where(u => userIds.Contains(u.Id))
                    .Select(u => new { u.Id, Name = (u.FirstName + " " + u.LastName).Trim(), u.UserName })
                    .ToListAsync())
                    .ToDictionary(x => x.Id, x => string.IsNullOrWhiteSpace(x.Name) ? x.UserName ?? string.Empty : x.Name);

            return Result<List<PacketRecordingView>>.Ok(recordings.Select(x => new PacketRecordingView
            {
                Id = x.Id,
                ClientId = x.ClientId,
                ClientName = x.Client?.Name ?? "A removed kiosk",
                FileId = x.FileId,
                FileName = x.File?.FileName ?? string.Empty,
                RecordedAtUtc = DateTime.SpecifyKind(x.RecordedAtUtc, DateTimeKind.Utc),
                Duration = TimeSpan.FromMilliseconds(x.DurationMs),
                PacketCount = x.PacketCount,
                DroppedCount = x.DroppedCount,
                GameCount = x.GameCount,
                IsComplete = x.IsComplete,
                Note = x.Note,
                RecordedByName = x.RecordedByUserId != null ? names.GetValueOrDefault(x.RecordedByUserId) : null,
            }).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error listing packet recordings");
            return Result<List<PacketRecordingView>>.Fail($"Failed to load the recordings: {ex.Message}");
        }
    }

    public async Task<Result<bool>> DeleteRecordingAsync(Guid recordingId)
    {
        try
        {
            if (!await IsAdminAsync())
            {
                return Result<bool>.Fail(NotAllowed);
            }

            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            PacketRecording? recording = await ctx.PacketRecordings
                .TagWith("The packet recording being deleted")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == recordingId && x.DeleteDate == null);

            if (recording == null)
            {
                return Result<bool>.Fail("That recording isn't there any more.");
            }

            recording.DeleteDate = DateTime.UtcNow;
            await ctx.SaveChangesAsync();

            logger.LogInformation("Recording {RecordingId} was removed from the list", recordingId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting packet recording {RecordingId}", recordingId);
            return Result<bool>.Fail($"Failed to delete the recording: {ex.Message}");
        }
    }

    private async Task<Result<PacketCaptureStateDTO>> SendAsync(
        Guid clientId,
        string method,
        object? argument,
        string action,
        Func<Client, string, Task>? onAccepted = null,
        Func<Client, string, Task>? beforeSend = null,
        Action<Client>? onRefused = null)
    {
        Client? sentTo = null;

        try
        {
            if (!await IsAdminAsync())
            {
                return Result<PacketCaptureStateDTO>.Fail(NotAllowed);
            }

            Result<Client?> clientResult = await clientService.GetClientFromIdAsync(clientId);

            if (!clientResult.IsSuccess || clientResult.Data == null)
            {
                return Result<PacketCaptureStateDTO>.Fail(NotFound);
            }

            Client client = clientResult.Data;

            Result<bool> connectedResult = await clientService.IsClientConnectedAsync(clientId);

            if (!connectedResult.IsSuccess)
            {
                return Result<PacketCaptureStateDTO>.Fail(connectedResult.Error!);
            }

            // MostRecentConnectionId outlives the connection, so an invoke on it would just time out.
            if (!connectedResult.Data || string.IsNullOrEmpty(client.MostRecentConnectionId))
            {
                return Result<PacketCaptureStateDTO>.Fail("This kiosk isn't connected right now.");
            }

            if (!PacketCaptureRules.IsSupportedBy(client.ReportedClientVersion) && !string.IsNullOrWhiteSpace(client.ReportedClientVersion))
            {
                return Result<PacketCaptureStateDTO>.Fail(TooOldMessage(client.ReportedClientVersion));
            }

            if (!store.TryBegin(clientId, out string? busyReason))
            {
                return Result<PacketCaptureStateDTO>.Fail(busyReason!);
            }

            try
            {
                Result<string> userIdResult = await securityService.GetCurrentUserIdAsync();
                string userId = userIdResult.Data ?? string.Empty;

                sentTo = client;

                if (beforeSend != null)
                {
                    await beforeSend(client, userId);
                }

                logger.LogInformation("User {UserId} asked client {ClientId} to {Action}", userId, clientId, action);

                PacketCaptureCommandResultDTO? reply;

                using (CancellationTokenSource timeout = new(ReplyTimeout))
                {
                    try
                    {
                        ISingleClientProxy kiosk = hubContext.Clients.Client(client.MostRecentConnectionId!);

                        reply = argument == null
                            ? await kiosk.InvokeAsync<PacketCaptureCommandResultDTO>(method, timeout.Token)
                            : await kiosk.InvokeAsync<PacketCaptureCommandResultDTO>(method, argument, timeout.Token);
                    }
                    // As in KioskSelfTestService: a cancelled client result fails with a HubException,
                    // so a time-out is told apart from a kiosk with no handler by the token.
                    catch (Exception ex) when (ex is OperationCanceledException || (ex is HubException && timeout.IsCancellationRequested))
                    {
                        onRefused?.Invoke(client);
                        logger.LogWarning("Client {ClientId} did not answer the request to {Action} in time", clientId, action);
                        return Result<PacketCaptureStateDTO>.Fail($"The kiosk didn't answer within {ReplyTimeout.TotalSeconds:0} seconds. It may be frozen; try restarting it.");
                    }
                    catch (HubException ex)
                    {
                        // Raised when the kiosk has no handler, i.e. a client from before 1.0.50.
                        onRefused?.Invoke(client);
                        logger.LogWarning("Client {ClientId} could not {Action}: {Error}", clientId, action, ex.Message);
                        return Result<PacketCaptureStateDTO>.Fail(TooOldMessage(client.ReportedClientVersion));
                    }
                }

                if (reply == null)
                {
                    onRefused?.Invoke(client);
                    return Result<PacketCaptureStateDTO>.Fail("The kiosk sent back an empty answer.");
                }

                if (reply.State != null)
                {
                    store.SaveState(clientId, Sanitise(reply.State));
                }

                if (!reply.Accepted)
                {
                    onRefused?.Invoke(client);
                    return Result<PacketCaptureStateDTO>.Fail(Truncate(reply.Error, 300) ?? $"The kiosk couldn't {action}.");
                }

                if (onAccepted != null)
                {
                    await onAccepted(client, userId);
                }

                return Result<PacketCaptureStateDTO>.Ok(store.GetState(clientId) ?? new PacketCaptureStateDTO());
            }
            finally
            {
                store.End(clientId);
            }
        }
        catch (Exception ex)
        {
            // Undo whatever beforeSend set up (a replay session), so nothing lingers.
            if (sentTo != null)
            {
                onRefused?.Invoke(sentTo);
            }

            logger.LogError(ex, "Error asking client {ClientId} to {Action}", clientId, action);
            return Result<PacketCaptureStateDTO>.Fail($"Couldn't {action}: {ex.Message}");
        }
    }

    /// <summary>The kiosk's report is untrusted text: keep it short before anything shows it.</summary>
    public static PacketCaptureStateDTO Sanitise(PacketCaptureStateDTO state) => new()
    {
        Mode = Enum.IsDefined(state.Mode) ? state.Mode : PacketCaptureMode.Idle,
        StartedUtc = state.StartedUtc,
        Packets = Math.Max(0, state.Packets),
        Dropped = Math.Max(0, state.Dropped),
        ProgressPercent = Math.Clamp(state.ProgressPercent, 0, 100),
        Speed = PacketCaptureRules.IsAllowedSpeed(state.Speed) ? state.Speed : 0,
        Name = Truncate(state.Name, StartPacketRecordingRequestDTO.MaxNoteLength),
        PendingUploads = Math.Max(0, state.PendingUploads),
        LastMessage = Truncate(state.LastMessage, 300),
        LastMessageIsError = state.LastMessageIsError,
        UpdatedUtc = DateTime.UtcNow,
    };

    private async Task<bool> IsAdminAsync()
        // A system caller (no signed-in user) sees every company: never let one through.
        => !tenant.IsSystem && tenant.CompanyId != null && await securityService.IsCurrentUserInRoleAsync("Admin");

    private static async Task<string> GetDisplayNameAsync(ApplicationDbContext ctx, string userId)
    {
        var user = await ctx.Users
            .Where(u => u.Id == userId)
            .Select(u => new { Name = (u.FirstName + " " + u.LastName).Trim(), u.UserName })
            .AsNoTracking()
            .TagWith("Name of the signed-in user, for labelling a packet recording")
            .TagWithCallSite()
            .FirstOrDefaultAsync();

        return !string.IsNullOrWhiteSpace(user?.Name) ? user.Name : user?.UserName ?? "an Admin";
    }

    private static string? Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];

    private static string TooOldMessage(string? reportedVersion)
    {
        string runs = string.IsNullOrWhiteSpace(reportedVersion)
            ? "an older Lanyard Client"
            : $"Lanyard Client {reportedVersion}";

        return $"This kiosk runs {runs}, which can't record or replay games (that needs {PacketCaptureRules.MinimumClientVersion} or later). Use Restart, then Restart Lanyard Client, to update it and try again.";
    }
}
