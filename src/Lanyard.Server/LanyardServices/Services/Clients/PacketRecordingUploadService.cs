using System.Text;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.LaserGame.Capture;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

public interface IPacketRecordingUploadService
{
    /// <summary>Checks an uploaded file is a laser game recording. A failure means the file is bad and retrying won't help.</summary>
    Task<Result<LaserCapture>> ValidateAsync(IFormFile file, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a validated recording in the company's "Packet captures" folder and lists it. A
    /// failure here is the server's problem, so the kiosk should try again later.
    /// </summary>
    Task<Result<PacketRecording>> SaveAsync(Guid clientId, IFormFile file, LaserCapture capture, CancellationToken cancellationToken);
}

/// <summary>
/// Takes a finished recording from a kiosk. Runs inside the kiosk's own authenticated request, so
/// the tenant filter is the kiosk's company: the file, folder and row all land there.
/// </summary>
public sealed class PacketRecordingUploadService(
    IFileService fileService,
    IPacketCaptureStore captureStore,
    IDbContextFactory<ApplicationDbContext> contextFactory,
    ILogger<PacketRecordingUploadService> logger) : IPacketRecordingUploadService
{
    public const string FolderName = "Packet captures";

    // A recording stops at MaxRecordingBytes; the footer and a little slack go on top.
    public const long MaxUploadBytes = PacketCaptureRules.MaxRecordingBytes + 1024 * 1024;

    private static readonly TimeZoneInfo Venue = FindVenueTimeZone();

    public async Task<Result<LaserCapture>> ValidateAsync(IFormFile file, CancellationToken cancellationToken)
    {
        if (file.Length <= 0)
        {
            return Result<LaserCapture>.Fail("The recording is empty.");
        }

        if (file.Length > MaxUploadBytes)
        {
            return Result<LaserCapture>.Fail($"Recordings can be up to {MaxUploadBytes / (1024 * 1024)} MB.");
        }

        if (!string.Equals(Path.GetExtension(file.FileName), LaserCaptureFormat.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            return Result<LaserCapture>.Fail($"Recordings must be {LaserCaptureFormat.FileExtension} files.");
        }

        try
        {
            await using Stream stream = file.OpenReadStream();
            LaserCapture capture = await LaserCaptureReader.ReadAsync(stream, cancellationToken);

            return capture.Packets.Count == 0
                ? Result<LaserCapture>.Fail("The recording has no game packets in it.")
                : Result<LaserCapture>.Ok(capture);
        }
        catch (LaserCaptureFormatException ex)
        {
            return Result<LaserCapture>.Fail($"That isn't a readable laser game recording: {ex.Message}");
        }
    }

    public async Task<Result<PacketRecording>> SaveAsync(Guid clientId, IFormFile file, LaserCapture capture, CancellationToken cancellationToken)
    {
        try
        {
            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync(cancellationToken);

            Client? client = await ctx.Clients
                .AsNoTracking()
                .TagWith("The kiosk uploading a packet recording, to name and attribute the file")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId, cancellationToken);

            if (client == null)
            {
                return Result<PacketRecording>.Fail("Couldn't find this kiosk.");
            }

            Result<Guid> folder = await EnsureFolderAsync(cancellationToken);

            if (!folder.IsSuccess)
            {
                return Result<PacketRecording>.Fail(folder.Error!);
            }

            DateTime recordedAtUtc = capture.Header.RecordedAtUtc == default ? DateTime.UtcNow : capture.Header.RecordedAtUtc.ToUniversalTime();

            // A kiosk that didn't hear the 200 sends the same file again: keep the first copy.
            PacketRecording? already = await ctx.PacketRecordings
                .AsNoTracking()
                .TagWith("Whether this recording was already stored (a kiosk retry), to keep the first copy")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.ClientId == clientId && x.RecordedAtUtc == recordedAtUtc && x.PacketCount == capture.Packets.Count && x.DeleteDate == null, cancellationToken);

            if (already != null)
            {
                logger.LogInformation("Client {ClientId} sent recording {RecordingId} again; keeping the copy already stored", clientId, already.Id);
                return Result<PacketRecording>.Ok(already);
            }

            string? requestedBy = captureStore.FindRecordingRequester(clientId, recordedAtUtc);

            FormFile renamed = new(file.OpenReadStream(), 0, file.Length, file.Name, BuildFileName(client.Name, recordedAtUtc))
            {
                Headers = new HeaderDictionary(),
                ContentType = "application/x-ndjson",
            };

            Result<FileMetadata> uploaded = await fileService.UploadFileAsync(renamed, folder.Data, requestedBy ?? $"Kiosk: {client.Name}", new FileUploadOptions(), cancellationToken);

            if (!uploaded.IsSuccess || uploaded.Data == null)
            {
                return Result<PacketRecording>.Fail(uploaded.Error ?? "Couldn't store the recording.");
            }

            PacketRecording recording = new()
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                FileId = uploaded.Data.Id,
                RecordedAtUtc = recordedAtUtc,
                UploadedAtUtc = DateTime.UtcNow,
                DurationMs = capture.Footer?.DurationMs ?? capture.DurationMs,
                PacketCount = capture.Packets.Count,
                DroppedCount = capture.Footer?.Dropped ?? 0,
                GameCount = capture.Footer?.Games ?? 0,
                IsComplete = capture.Footer != null && !capture.Truncated,
                Note = Truncate(capture.Header.Note, 200),
                ClientVersion = Truncate(capture.Header.ClientVersion, 32),
                RecordedByUserId = requestedBy,
            };

            ctx.PacketRecordings.Add(recording);
            await ctx.SaveChangesAsync(cancellationToken);

            if (requestedBy != null)
            {
                captureStore.ForgetRecordingRequester(clientId, requestedBy);
            }

            captureStore.NotifyRecordingSaved(clientId);

            logger.LogInformation("Client {ClientId} uploaded recording {RecordingId}: {Packets} packets, {Games} games, file {FileId}",
                clientId, recording.Id, recording.PacketCount, recording.GameCount, recording.FileId);

            return Result<PacketRecording>.Ok(recording);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error storing a recording from client {ClientId}", clientId);
            return Result<PacketRecording>.Fail($"Failed to store the recording: {ex.Message}");
        }
    }

    private async Task<Result<Guid>> EnsureFolderAsync(CancellationToken cancellationToken)
    {
        if (await FindFolderAsync(cancellationToken) is Guid existing)
        {
            return Result<Guid>.Ok(existing);
        }

        Result<Folder> created = await fileService.CreateFolderAsync(FolderName, null, "Lanyard", cancellationToken);

        if (created.IsSuccess && created.Data != null)
        {
            return Result<Guid>.Ok(created.Data.Id);
        }

        // Two kiosks uploading at once: the other one made it first.
        return await FindFolderAsync(cancellationToken) is Guid racedIn
            ? Result<Guid>.Ok(racedIn)
            : Result<Guid>.Fail(created.Error ?? "Couldn't create the Packet captures folder.");
    }

    private async Task<Guid?> FindFolderAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync(cancellationToken);

        string lowered = FolderName.ToLower();

        return await ctx.Folders
            .AsNoTracking()
            .TagWith("Id of the top-level packet recordings folder, found by name")
            .TagWithCallSite()
            .Where(x => x.ParentFolderId == null && x.IsActive && x.Name.ToLower() == lowered)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>A UTC time as the venue's clock showed it.</summary>
    public static DateTime ToVenueTime(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Venue);

    /// <summary>e.g. "Laser game 2026-11-28 15-04 Arena kiosk.lanyardcap", in venue time.</summary>
    public static string BuildFileName(string? kioskName, DateTime recordedAtUtc)
    {
        DateTime local = ToVenueTime(recordedAtUtc);

        StringBuilder safe = new();

        foreach (char c in kioskName ?? string.Empty)
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')
            {
                safe.Append(c);
            }
        }

        string kiosk = string.Join(' ', safe.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));

        if (kiosk.Length > 60)
        {
            kiosk = kiosk[..60].Trim();
        }

        return $"Laser game {local:yyyy-MM-dd HH-mm}{(kiosk.Length > 0 ? " " + kiosk : string.Empty)}{LaserCaptureFormat.FileExtension}";
    }

    private static TimeZoneInfo FindVenueTimeZone()
    {
        // Lanyard's venues are in the UK. IANA on Linux; Windows knows the same zone by another name.
        foreach (string id in new[] { "Europe/London", "GMT Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.Utc;
    }

    private static string? Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];
}
