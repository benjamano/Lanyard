using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.Speech;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.AudioClips;
using Lanyard.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.AudioClips;

public class AudioClipService(
    IDbContextFactory<ApplicationDbContext> factory,
    IFileService fileService,
    IAudioClipPlaybackService playback,
    ISecurityService securityService,
    ISpeechRenderService speech,
    ISpeechPreviewStore previews,
    ILogger<AudioClipService> logger) : IAudioClipService
{
    private const int MaxFadeMs = 10_000;

    public bool CanManage(LocationScope scope, int? locationId) =>
        locationId is int id ? SchedulingAccess.CanManageLocation(scope, id) : scope.IsAdmin;

    public async Task<Result<List<AudioClip>>> ListAsync(LocationScope scope)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<AudioClip> clips = await VisibleClips(ctx, scope)
                .AsNoTracking()
                .TagWithCallSite()
                .Include(x => x.Location)
                .Include(x => x.VoicePreset)
                .OrderBy(x => x.Name)
                .ToListAsync();

            return Result<List<AudioClip>>.Ok(clips);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to list audio clips");
            return Result<List<AudioClip>>.Fail($"Failed to load the clips: {ex.Message}");
        }
    }

    public async Task<Result<List<AudioClip>>> GetByIdsAsync(IReadOnlyCollection<Guid> clipIds, int? companyId)
    {
        if (clipIds.Count == 0)
        {
            return Result<List<AudioClip>>.Ok([]);
        }

        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            IQueryable<AudioClip> query = ctx.AudioClips
                .AsNoTracking()
                .TagWith("Clips by id for a soundboard, optionally limited to one company")
                .TagWithCallSite()
                .Include(x => x.Location)
                .Where(x => clipIds.Contains(x.Id) && x.DeleteDate == null);

            if (companyId is int id)
            {
                query = query.Where(x => x.CompanyId == id);
            }

            return Result<List<AudioClip>>.Ok(await query.ToListAsync());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load {Count} audio clips for a soundboard", clipIds.Count);
            return Result<List<AudioClip>>.Fail($"Failed to load the clips: {ex.Message}");
        }
    }

    public async Task<Result<AudioClip>> UploadAsync(LocationScope scope, IFormFile file, AudioClipDetails details, string userId, CancellationToken ct = default)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            string? error = await CheckDetailsAsync(ctx, scope, details);
            if (error is not null)
            {
                return Result<AudioClip>.Fail(error);
            }

            Result<double> inspected = AudioClipFileCheck.Inspect(file.FileName, file.Length, file.OpenReadStream);
            if (!inspected.IsSuccess)
            {
                return Result<AudioClip>.Fail(inspected.Error!);
            }

            // Not added to the music library: a clip isn't a song and mustn't turn up in playlists.
            Result<FileMetadata> uploaded = await fileService.UploadFileAsync(file, null, userId, new FileUploadOptions(AddAudioToMusicLibrary: false, IsSystemFile: true), ct);
            if (!uploaded.IsSuccess || uploaded.Data is null)
            {
                return Result<AudioClip>.Fail(uploaded.Error ?? "Couldn't store the file.");
            }

            return await AddClipAsync(ctx, details, uploaded.Data.Id, inspected.Data, userId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to upload audio clip {FileName}", file.FileName);
            return Result<AudioClip>.Fail($"Failed to upload the clip: {ex.Message}");
        }
    }

    public async Task<Result<AudioClip>> CreateFromFileAsync(LocationScope scope, Guid fileId, AudioClipDetails details, string userId, CancellationToken ct = default)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            string? error = await CheckDetailsAsync(ctx, scope, details);
            if (error is not null)
            {
                return Result<AudioClip>.Fail(error);
            }

            FileMetadata? file = await ctx.FileMetadata
                .AsNoTracking()
                .TagWith("The file a new audio clip is made from, if it is still active")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == fileId && x.IsActive, ct);

            if (file is null)
            {
                return Result<AudioClip>.Fail("That file no longer exists.");
            }

            // The file's bytes are checked below, as for an upload; size first, so a huge file is
            // never read in.
            if (file.FileSize > AudioClipFileCheck.MaxBytes)
            {
                return Result<AudioClip>.Fail($"Clips can be at most {AudioClipFileCheck.MaxBytes / (1024 * 1024)} MB.");
            }

            Result<FileContent> content = await fileService.OpenFileContentAsync(file.Id, null, ct);
            if (!content.IsSuccess || content.Data is null)
            {
                return Result<AudioClip>.Fail(content.Error ?? "Couldn't read the file.");
            }

            using MemoryStream copy = new();
            await using (content.Data)
            {
                await content.Data.Stream.CopyToAsync(copy, ct);
            }

            byte[] bytes = copy.ToArray();
            Result<double> inspected = AudioClipFileCheck.Inspect(file.FileName, bytes.LongLength, () => new MemoryStream(bytes, writable: false));
            if (!inspected.IsSuccess)
            {
                return Result<AudioClip>.Fail(inspected.Error!);
            }

            return await AddClipAsync(ctx, details, file.Id, inspected.Data, userId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to make an audio clip from file {FileId}", fileId);
            return Result<AudioClip>.Fail($"Failed to add the clip: {ex.Message}");
        }
    }

    public async Task<Result<AudioClip>> UpdateAsync(LocationScope scope, Guid clipId, AudioClipDetails details)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            AudioClip? clip = await ctx.AudioClips
                .TagWith("The clip being edited, to save its new details")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clipId && x.DeleteDate == null);

            if (clip is null)
            {
                return Result<AudioClip>.Fail("Audio clip not found.");
            }

            // Both where it is now and where it's moving to must be the caller's to manage.
            if (!CanManage(scope, clip.LocationId))
            {
                return Result<AudioClip>.Fail(NotYoursError(clip.LocationId));
            }

            string? error = await CheckDetailsAsync(ctx, scope, details);
            if (error is not null)
            {
                return Result<AudioClip>.Fail(error);
            }

            // An announcement using a one-location preset has to stay at that location.
            if (clip.VoicePresetId is Guid presetId)
            {
                Result<AudioClipSpeech> stillUsable = await ResolveVoiceAsync(
                    ctx, new AudioClipSpeech(clip.SpeechText ?? string.Empty, new SpeechVoiceSettings(SpeechVoiceCatalogue.DefaultVoiceId), presetId), details.LocationId, CancellationToken.None);

                if (!stillUsable.IsSuccess)
                {
                    return Result<AudioClip>.Fail(stillUsable.Error!);
                }
            }

            Apply(clip, details);
            clip.UpdateDate = DateTime.UtcNow;

            await ctx.SaveChangesAsync();

            logger.LogInformation("Audio clip {ClipId} updated", clip.Id);

            return Result<AudioClip>.Ok(clip);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update audio clip {ClipId}", clipId);
            return Result<AudioClip>.Fail($"Failed to save the clip: {ex.Message}");
        }
    }

    public IReadOnlyList<SpeechVoiceOption> ListVoices() => speech.ListVoices();

    public async Task<Result<AudioClip>> CreateSpeechAsync(LocationScope scope, AudioClipSpeech request, AudioClipDetails details, string userId, CancellationToken ct = default)
    {
        Guid? storedFileId = null;

        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            string? error = await CheckDetailsAsync(ctx, scope, details);
            if (error is not null)
            {
                return Result<AudioClip>.Fail(error);
            }

            Result<AudioClipSpeech> resolved = await ResolveVoiceAsync(ctx, request, details.LocationId, ct);
            if (!resolved.IsSuccess)
            {
                return Result<AudioClip>.Fail(resolved.Error!);
            }

            request = resolved.Data!;

            error = ValidateWords(request);
            if (error is not null)
            {
                return Result<AudioClip>.Fail(error);
            }

            Guid clipId = Guid.CreateVersion7();

            Result<(FileMetadata File, RenderedSpeech Speech)> stored = await RenderAndStoreAsync(clipId, request, userId, ct);
            if (!stored.IsSuccess)
            {
                return Result<AudioClip>.Fail(stored.Error!);
            }

            storedFileId = stored.Data.File.Id;

            AudioClip clip = new()
            {
                Id = clipId,
                Kind = AudioClipKind.Speech,
                CreateDate = DateTime.UtcNow,
                CreatedByUserId = userId
            };

            Apply(clip, details);
            ApplySpeech(clip, request, stored.Data.File.Id, stored.Data.Speech);

            ctx.AudioClips.Add(clip);
            await ctx.SaveChangesAsync(ct);

            logger.LogInformation("Speech audio clip {ClipId} added with voice {VoiceId}", clip.Id, clip.SpeechVoiceId);

            return Result<AudioClip>.Ok(clip);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add a speech audio clip");
            await DeleteRenderAsync(storedFileId);
            return Result<AudioClip>.Fail($"Failed to add the announcement: {ex.Message}");
        }
    }

    public async Task<Result<AudioClip>> UpdateSpeechAsync(LocationScope scope, Guid clipId, AudioClipSpeech request, AudioClipDetails details, string userId, CancellationToken ct = default)
    {
        Guid? storedFileId = null;

        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            AudioClip? clip = await ctx.AudioClips
                .TagWith("The speech clip being edited, to re-render its announcement")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clipId && x.DeleteDate == null, ct);

            if (clip is null)
            {
                return Result<AudioClip>.Fail("Audio clip not found.");
            }

            if (clip.Kind != AudioClipKind.Speech)
            {
                return Result<AudioClip>.Fail("Only a typed announcement can have its words changed. To use different audio, add a new clip.");
            }

            if (!CanManage(scope, clip.LocationId))
            {
                return Result<AudioClip>.Fail(NotYoursError(clip.LocationId));
            }

            string? error = await CheckDetailsAsync(ctx, scope, details);
            if (error is not null)
            {
                return Result<AudioClip>.Fail(error);
            }

            Result<AudioClipSpeech> resolved = await ResolveVoiceAsync(ctx, request, details.LocationId, ct);
            if (!resolved.IsSuccess)
            {
                return Result<AudioClip>.Fail(resolved.Error!);
            }

            request = resolved.Data!;

            error = ValidateWords(request);
            if (error is not null)
            {
                return Result<AudioClip>.Fail(error);
            }

            Guid? previousFileId = clip.FileMetadataId;
            bool rerender = clip.SpeechRenderKey != speech.RenderKeyFor(request.StoredText, request.Voice) || clip.FileMetadataId is null;

            Apply(clip, details);
            clip.VoicePresetId = request.VoicePresetId;
            clip.SpeechText = SpeechRenderService.Clean(request.Text);
            clip.SpeechFallbackText = SpeechTemplate.HasParts(request.Text) ? SpeechRenderService.Clean(request.FallbackText) : null;

            if (rerender)
            {
                Result<(FileMetadata File, RenderedSpeech Speech)> stored = await RenderAndStoreAsync(clip.Id, request, userId, ct);
                if (!stored.IsSuccess)
                {
                    return Result<AudioClip>.Fail(stored.Error!);
                }

                storedFileId = stored.Data.File.Id;
                ApplySpeech(clip, request, stored.Data.File.Id, stored.Data.Speech);
            }

            clip.UpdateDate = DateTime.UtcNow;
            await ctx.SaveChangesAsync(ct);
            storedFileId = null;

            if (rerender)
            {
                await AfterRerenderAsync(ctx, clip, previousFileId, ct);
            }

            logger.LogInformation("Speech audio clip {ClipId} updated (rendered again: {Rerendered})", clip.Id, rerender);

            return Result<AudioClip>.Ok(clip);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update speech audio clip {ClipId}", clipId);
            await DeleteRenderAsync(storedFileId);
            return Result<AudioClip>.Fail($"Failed to save the announcement: {ex.Message}");
        }
    }

    public async Task<Result<int>> RerenderForPresetAsync(LocationScope scope, Guid presetId, string userId, CancellationToken ct = default)
    {
        int spoken = 0;
        HashSet<int?> changedLocations = [];

        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            var preset = await ctx.VoicePresets
                .AsNoTracking()
                .TagWith("Location of the voice preset being re-rendered, for the permission check")
                .TagWithCallSite()
                .Where(x => x.Id == presetId && x.DeleteDate == null)
                .Select(x => new { x.LocationId })
                .FirstOrDefaultAsync(ct);

            if (preset is null)
            {
                return Result<int>.Fail("Voice preset not found.");
            }

            if (!CanManage(scope, preset.LocationId))
            {
                return Result<int>.Fail(NotYoursError(preset.LocationId));
            }

            List<AudioClip> clips = await ctx.AudioClips
                .TagWith("Speech clips using this voice preset, to re-render them with its new voice")
                .TagWithCallSite()
                .Where(x => x.VoicePresetId == presetId && x.DeleteDate == null && x.Kind == AudioClipKind.Speech)
                .ToListAsync(ct);

            foreach (AudioClip clip in clips)
            {
                Result<AudioClipSpeech> resolved = await ResolveVoiceAsync(
                    ctx,
                    new AudioClipSpeech(clip.SpeechText ?? string.Empty, new SpeechVoiceSettings(clip.SpeechVoiceId ?? SpeechVoiceCatalogue.DefaultVoiceId), presetId, clip.SpeechFallbackText),
                    clip.LocationId,
                    ct);

                if (!resolved.IsSuccess || speech.RenderKeyFor(resolved.Data!.StoredText, resolved.Data.Voice) == clip.SpeechRenderKey)
                {
                    continue;
                }

                Guid? previousFileId = clip.FileMetadataId;
                Result<(FileMetadata File, RenderedSpeech Speech)> stored = await RenderAndStoreAsync(clip.Id, resolved.Data, userId, ct);

                if (!stored.IsSuccess)
                {
                    return Result<int>.Fail($"Couldn't speak \"{clip.Name}\" again: {stored.Error}");
                }

                ApplySpeech(clip, resolved.Data, stored.Data.File.Id, stored.Data.Speech);
                clip.UpdateDate = DateTime.UtcNow;

                try
                {
                    await ctx.SaveChangesAsync(ct);
                }
                catch
                {
                    await DeleteRenderAsync(stored.Data.File.Id);
                    throw;
                }

                if (previousFileId is Guid oldFile && oldFile != clip.FileMetadataId)
                {
                    await DeleteRenderAsync(oldFile);
                }

                changedLocations.Add(clip.LocationId);
                spoken++;
            }

            await PrefetchAsync(ctx, changedLocations, ct);

            logger.LogInformation("Spoke {Count} announcements again after voice preset {PresetId} changed", spoken, presetId);

            return Result<int>.Ok(spoken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to speak announcements again for voice preset {PresetId}", presetId);

            try
            {
                await using ApplicationDbContext prefetchCtx = await factory.CreateDbContextAsync(CancellationToken.None);
                await PrefetchAsync(prefetchCtx, changedLocations, CancellationToken.None);
            }
            catch
            {
                // Only an optimisation; the failure above is what's reported.
            }

            return Result<int>.Fail($"Failed to update the announcements using this preset ({spoken} done): {ex.Message}");
        }
    }

    public async Task<Result<Guid>> PreviewSpeechAsync(LocationScope scope, AudioClipSpeech request, string userId, CancellationToken ct = default)
    {
        try
        {
            // The same people who can add or edit an announcement: rendering takes a voice's
            // full attention for a moment, so it isn't open to everyone who can press Play.
            if (!scope.IsAdmin && !scope.IsManager)
            {
                return Result<Guid>.Fail("Only a manager or an admin can make announcements.");
            }

            if (request.VoicePresetId is not null)
            {
                await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

                // A preview may use any preset the caller can see: company-wide ones, their own
                // location's, or (an Admin) any.
                bool visible = scope.IsAdmin || await ctx.VoicePresets
                    .TagWith("Whether the voice preset is visible to this user (company-wide or their location)")
                    .TagWithCallSite()
                    .AnyAsync(
                    x => x.Id == request.VoicePresetId && (x.LocationId == null || x.LocationId == scope.LocationId), ct);

                if (!visible)
                {
                    return Result<Guid>.Fail("That voice preset no longer exists.");
                }

                Result<AudioClipSpeech> resolved = await ResolveVoiceAsync(ctx, request, clipLocationId: null, ct, checkLocation: false);
                if (!resolved.IsSuccess)
                {
                    return Result<Guid>.Fail(resolved.Error!);
                }

                request = resolved.Data!;
            }

            string? partsError = SpeechTemplate.Validate(request.Text, fallback: "-");
            if (partsError is not null)
            {
                return Result<Guid>.Fail(partsError);
            }

            // Live parts are filled with examples ("Ava", "2 minutes"), so it sounds like the real thing.
            string words = await SpeechTemplate.FillAsync(request.Text, key => Task.FromResult<string?>(SpeechTemplate.ExampleFor(key))) ?? request.Text;

            Result<RenderedSpeech> rendered = await speech.RenderAsync(words, request.Voice, ct);
            if (!rendered.IsSuccess || rendered.Data is null)
            {
                return Result<Guid>.Fail(rendered.Error ?? "Couldn't make the preview.");
            }

            return Result<Guid>.Ok(previews.Add(rendered.Data.Wav, userId));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to preview speech");
            return Result<Guid>.Fail($"Failed to make the preview: {ex.Message}");
        }
    }

    public async Task<Result<bool>> DeleteAsync(LocationScope scope, Guid clipId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            AudioClip? clip = await ctx.AudioClips
                .TagWith("The clip being deleted")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clipId && x.DeleteDate == null);

            if (clip is null)
            {
                return Result<bool>.Fail("Audio clip not found.");
            }

            if (!CanManage(scope, clip.LocationId))
            {
                return Result<bool>.Fail(NotYoursError(clip.LocationId));
            }

            // Soft: the play history still points at it. An uploaded file stays in the file
            // manager; a rendered announcement belongs to the clip alone, so it goes with it.
            clip.DeleteDate = DateTime.UtcNow;

            // The play history only needs the name; the words could name someone.
            if (clip.Kind == AudioClipKind.Speech)
            {
                clip.SpeechText = null;
                clip.SpeechFallbackText = null;
            }

            await ctx.SaveChangesAsync();

            if (clip.Kind == AudioClipKind.Speech)
            {
                await DeleteRenderAsync(clip.FileMetadataId);
            }

            logger.LogInformation("Audio clip {ClipId} deleted", clip.Id);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete audio clip {ClipId}", clipId);
            return Result<bool>.Fail($"Failed to delete the clip: {ex.Message}");
        }
    }

    public async Task<Result<List<AudioClipFileOption>>> ListAudioFilesAsync(LocationScope scope)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<FileMetadata> files = await ctx.FileMetadata
                .AsNoTracking()
                .TagWith("Active audio files not already used by a speech clip, for the clip file picker")
                .TagWithCallSite()
                .Where(x => x.IsActive && x.FileSize <= AudioClipFileCheck.MaxBytes
                    && !ctx.AudioClips.Any(c => c.FileMetadataId == x.Id && c.Kind == AudioClipKind.Speech)
                    && (x.FileName.ToLower().EndsWith(".mp3") || x.FileName.ToLower().EndsWith(".wav") || x.FileName.ToLower().EndsWith(".m4a")))
                .OrderBy(x => x.FileName)
                .ToListAsync();

            return Result<List<AudioClipFileOption>>.Ok(files
                .Where(x => AudioClipFormats.ExtensionOf(x.FileName) is not null)
                .Select(x => new AudioClipFileOption(x.Id, x.FileName))
                .ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to list audio files for clips");
            return Result<List<AudioClipFileOption>>.Fail($"Failed to load the files: {ex.Message}");
        }
    }

    public async Task<Result<List<AudioClipKiosk>>> ListKiosksAsync(LocationScope scope)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            var kiosks = await KioskQuery(ctx, scope)
                .AsNoTracking()
                .TagWithCallSite()
                .OrderBy(x => x.Location!.Name)
                .ThenBy(x => x.Name)
                .Select(x => new { x.Id, x.Name, x.LocationId, LocationName = x.Location!.Name, x.MostRecentConnectionId, x.ReportedClientVersion })
                .ToListAsync();

            HashSet<int> clipsOn = await CompanyFeatureQueries.GetEnabledLocationIdsAsync(ctx, CompanyFeature.AudioClips);

            return Result<List<AudioClipKiosk>>.Ok(kiosks
                .Select(x => new AudioClipKiosk(
                    x.Id,
                    x.Name,
                    x.LocationId,
                    x.LocationName,
                    IsOnline(x.MostRecentConnectionId),
                    IsRecentEnough(x.ReportedClientVersion),
                    x.ReportedClientVersion,
                    x.LocationId is not int locationId || clipsOn.Contains(locationId)))
                .ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to list kiosks for audio clips");
            return Result<List<AudioClipKiosk>>.Fail($"Failed to load the kiosks: {ex.Message}");
        }
    }

    public async Task<Result<List<AudioClipKioskOutcome>>> PlayAsync(LocationScope scope, Guid clipId, IReadOnlyCollection<Guid> clientIds, string userId)
    {
        try
        {
            if (!await CanPlayAsync(scope))
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("You don't have permission to play audio clips.");
            }

            if (scope.CompanyId is not int companyId)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Couldn't work out which company you're signed in to.");
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            bool canSeeClip = await VisibleClips(ctx, scope).AnyAsync(x => x.Id == clipId);
            if (!canSeeClip)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Audio clip not found.");
            }

            List<Guid> allowed = await KioskQuery(ctx, scope).Where(x => clientIds.Contains(x.Id)).Select(x => x.Id).ToListAsync();
            if (allowed.Count != clientIds.Distinct().Count())
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("You can only play clips on the kiosks at your own location.");
            }

            return await playback.PlayAsync(new AudioClipPlayRequest(clipId, allowed, companyId, AudioClipPlaySource.Manual, userId));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to play audio clip {ClipId}", clipId);
            return Result<List<AudioClipKioskOutcome>>.Fail($"Failed to play the clip: {ex.Message}");
        }
    }

    public async Task<Result<bool>> StopAsync(LocationScope scope, Guid clientId)
    {
        try
        {
            if (!await CanPlayAsync(scope) || scope.CompanyId is not int companyId)
            {
                return Result<bool>.Fail("You don't have permission to stop audio clips.");
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            if (!await KioskQuery(ctx, scope).AnyAsync(x => x.Id == clientId))
            {
                return Result<bool>.Fail("You can only stop clips on the kiosks at your own location.");
            }

            return await playback.StopAsync(clientId, companyId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to stop the audio clip on kiosk {ClientId}", clientId);
            return Result<bool>.Fail($"Failed to stop the clip: {ex.Message}");
        }
    }

    public async Task<Result<List<AudioClipPlaySummary>>> ListRecentPlaysAsync(LocationScope scope, int take = 20)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            IQueryable<AudioClipPlay> plays = ctx.AudioClipPlays.AsNoTracking().TagWith("Recent clip plays on the kiosks this user can see, for the recent plays list").TagWithCallSite();

            if (!scope.IsAdmin)
            {
                plays = plays.Where(x => x.Client!.LocationId == scope.LocationId);
            }

            var recent = await plays
                .OrderByDescending(x => x.RequestedAtUtc)
                .Take(Math.Clamp(take, 1, 100))
                .Select(x => new
                {
                    x.Id,
                    ClipName = x.AudioClip == null ? "Live announcement" : x.AudioClip.Name,
                    x.AnnouncementText,
                    KioskName = x.Client!.Name,
                    x.Source,
                    x.Status,
                    x.Error,
                    FirstName = x.TriggeredByUser == null ? null : x.TriggeredByUser.FirstName,
                    LastName = x.TriggeredByUser == null ? null : x.TriggeredByUser.LastName,
                    x.RequestedAtUtc
                })
                .ToListAsync();

            return Result<List<AudioClipPlaySummary>>.Ok(recent
                .Select(x => new AudioClipPlaySummary(
                    x.Id,
                    x.ClipName,
                    x.KioskName,
                    x.Source,
                    x.Status,
                    x.Error,
                    string.Join(' ', new[] { x.FirstName, x.LastName }.Where(n => !string.IsNullOrWhiteSpace(n))) is { Length: > 0 } name ? name : null,
                    x.RequestedAtUtc,
                    x.AnnouncementText))
                .ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to list recent audio clip plays");
            return Result<List<AudioClipPlaySummary>>.Fail($"Failed to load recent plays: {ex.Message}");
        }
    }

    // SignalRControlHub.ConnectedIds is process-static, so tests override this.
    protected virtual bool IsOnline(string? connectionId) =>
        !string.IsNullOrEmpty(connectionId) && SignalRControlHub.ConnectedIds.Contains(connectionId);

    private async Task<bool> CanPlayAsync(LocationScope scope) =>
        scope.IsAdmin || scope.IsManager || await securityService.IsCurrentUserInRoleAsync(AudioClipRoles.CanPlayAudioClips);

    // Everyone sees company-wide clips; a clip limited to a location is only seen there (an
    // Admin sees them all).
    private static IQueryable<AudioClip> VisibleClips(ApplicationDbContext ctx, LocationScope scope)
    {
        IQueryable<AudioClip> clips = ctx.AudioClips
            .TagWith("Audio clips not deleted that this user can see (company-wide, or their location's)").TagWithCallSite()
            .Where(x => x.DeleteDate == null);

        return scope.IsAdmin ? clips : clips.Where(x => x.LocationId == null || x.LocationId == scope.LocationId);
    }

    // An Admin can play on any kiosk in the company; anyone else only at their own location.
    private static IQueryable<Client> KioskQuery(ApplicationDbContext ctx, LocationScope scope)
    {
        IQueryable<Client> kiosks = ctx.Clients
            .TagWith("Kiosks at a location that this user may play clips on (all for an Admin, else their own)").TagWithCallSite()
            .Where(x => x.LocationId != null);

        return scope.IsAdmin ? kiosks : kiosks.Where(x => x.LocationId == scope.LocationId);
    }

    private async Task<string?> CheckDetailsAsync(ApplicationDbContext ctx, LocationScope scope, AudioClipDetails details)
    {
        if (!CanManage(scope, details.LocationId))
        {
            return NotYoursError(details.LocationId);
        }

        string name = details.Name?.Trim() ?? string.Empty;

        if (name.Length == 0)
        {
            return "Give the clip a name.";
        }

        if (name.Length > AudioClip.NameMaxLength)
        {
            return $"The name can be at most {AudioClip.NameMaxLength} characters.";
        }

        if (details.Volume is < 0 or > 100 || details.DuckToPercent is < 0 or > 100)
        {
            return "Volumes go from 0 to 100%.";
        }

        if (details.FadeDownMs is < 0 or > MaxFadeMs || details.FadeUpMs is < 0 or > MaxFadeMs)
        {
            return $"Fades can be at most {MaxFadeMs / 1000} seconds.";
        }

        if (details.LocationId is int locationId && !await ctx.Locations
            .TagWith("Whether the location chosen for a clip exists and is active")
            .TagWithCallSite()
            .AnyAsync(x => x.Id == locationId && x.IsActive))
        {
            return "That location doesn't exist.";
        }

        return null;
    }

    private async Task<Result<AudioClip>> AddClipAsync(ApplicationDbContext ctx, AudioClipDetails details, Guid fileId, double durationSeconds, string userId)
    {
        AudioClip clip = new()
        {
            Id = Guid.CreateVersion7(),
            FileMetadataId = fileId,
            DurationSeconds = durationSeconds,
            CreateDate = DateTime.UtcNow,
            CreatedByUserId = userId
        };

        Apply(clip, details);

        ctx.AudioClips.Add(clip);
        await ctx.SaveChangesAsync();

        logger.LogInformation("Audio clip {ClipId} added from file {FileId}", clip.Id, fileId);

        return Result<AudioClip>.Ok(clip);
    }

    private static void Apply(AudioClip clip, AudioClipDetails details)
    {
        clip.Name = details.Name.Trim();
        clip.LocationId = details.LocationId;
        clip.Volume = details.Volume;
        clip.DuckToPercent = details.DuckToPercent;
        clip.FadeDownMs = details.FadeDownMs;
        clip.FadeUpMs = details.FadeUpMs;
    }

    // The words (with their live parts) and the fallback each have to be sayable.
    private string? ValidateWords(AudioClipSpeech request) =>
        SpeechTemplate.Validate(request.Text, request.FallbackText)
        ?? speech.Validate(request.Text, request.Voice)
        ?? (SpeechTemplate.HasParts(request.Text) ? speech.Validate(request.FallbackText, request.Voice) : null);

    // With a preset, its voice, speed and pitch replace whatever the request carried. A preset
    // limited to one location can only be used by clips at that location.
    private static async Task<Result<AudioClipSpeech>> ResolveVoiceAsync(ApplicationDbContext ctx, AudioClipSpeech request, int? clipLocationId, CancellationToken ct, bool checkLocation = true)
    {
        // Effects only come from presets: a clip's own voice settings don't store any, so they'd
        // be lost the next time it was saved.
        if (request.VoicePresetId is not Guid presetId)
        {
            return Result<AudioClipSpeech>.Ok(request with { Voice = request.Voice with { Effects = null } });
        }

        VoicePreset? preset = await ctx.VoicePresets
            .AsNoTracking()
            .TagWith("The voice preset an announcement uses, to take its voice settings")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == presetId && x.DeleteDate == null, ct);

        if (preset is null)
        {
            return Result<AudioClipSpeech>.Fail("That voice preset no longer exists.");
        }

        if (checkLocation && preset.LocationId is int presetLocation && presetLocation != clipLocationId)
        {
            return Result<AudioClipSpeech>.Fail($"The preset \"{preset.Name}\" is only for one location, so this announcement has to play only there too.");
        }

        return Result<AudioClipSpeech>.Ok(request with
        {
            Voice = new SpeechVoiceSettings(preset.VoiceId, preset.Rate, preset.Pitch, SpeechEffectCatalogue.Parse(preset.EffectsJson))
        });
    }

    // After a clip's audio was replaced: the old file goes, and the kiosks that play the clip on a
    // schedule or from an automation rule fetch the new version now rather than at the moment.
    private async Task AfterRerenderAsync(ApplicationDbContext ctx, AudioClip clip, Guid? previousFileId, CancellationToken ct)
    {
        if (previousFileId is Guid oldFile && oldFile != clip.FileMetadataId)
        {
            await DeleteRenderAsync(oldFile);
        }

        await PrefetchAsync(ctx, [clip.LocationId], ct);
    }

    // One prefetch per location, however many clips there changed. A null location means a clip
    // that plays everywhere, so every active location.
    private async Task PrefetchAsync(ApplicationDbContext ctx, IReadOnlyCollection<int?> clipLocations, CancellationToken ct)
    {
        if (clipLocations.Count == 0)
        {
            return;
        }

        HashSet<int> locations = clipLocations.Contains(null)
            ? (await ctx.Locations.AsNoTracking().TagWith("Active locations, to prefetch a company-wide clip on each one").TagWithCallSite().Where(x => x.IsActive).Select(x => x.Id).ToListAsync(ct)).ToHashSet()
            : clipLocations.OfType<int>().ToHashSet();

        foreach (int locationId in locations)
        {
            await playback.PrefetchScheduledClipsAsync(locationId);
        }
    }

    private static void ApplySpeech(AudioClip clip, AudioClipSpeech request, Guid fileId, RenderedSpeech rendered)
    {
        clip.VoicePresetId = request.VoicePresetId;
        clip.SpeechText = SpeechRenderService.Clean(request.Text);
        clip.SpeechFallbackText = SpeechTemplate.HasParts(request.Text) ? SpeechRenderService.Clean(request.FallbackText) : null;
        clip.SpeechVoiceId = request.Voice.VoiceId;
        clip.SpeechRate = Math.Round(request.Voice.Rate, 2);
        clip.SpeechPitch = request.Voice.Pitch;
        clip.SpeechRenderKey = rendered.RenderKey;
        clip.FileMetadataId = fileId;
        clip.DurationSeconds = rendered.DurationSeconds;
    }

    // Renders the words and stores them as a hidden file (like an uploaded clip's), checked the
    // same way an upload is.
    private async Task<Result<(FileMetadata File, RenderedSpeech Speech)>> RenderAndStoreAsync(Guid clipId, AudioClipSpeech request, string userId, CancellationToken ct)
    {
        Result<RenderedSpeech> rendered = await speech.RenderAsync(request.StoredText, request.Voice, ct);
        if (!rendered.IsSuccess || rendered.Data is null)
        {
            return Result<(FileMetadata, RenderedSpeech)>.Fail(rendered.Error ?? "Couldn't make the announcement.");
        }

        byte[] wav = rendered.Data.Wav;
        string fileName = $"announcement-{clipId:N}.wav";

        Result<double> inspected = AudioClipFileCheck.Inspect(fileName, wav.LongLength, () => new MemoryStream(wav, writable: false));
        if (!inspected.IsSuccess)
        {
            return Result<(FileMetadata, RenderedSpeech)>.Fail(inspected.Error!);
        }

        using MemoryStream stream = new(wav, writable: false);
        IFormFile file = new FormFile(stream, 0, wav.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = AudioClipFormats.ContentTypeFor(fileName)
        };

        Result<FileMetadata> uploaded = await fileService.UploadFileAsync(file, null, userId, new FileUploadOptions(AddAudioToMusicLibrary: false, IsSystemFile: true), ct);
        if (!uploaded.IsSuccess || uploaded.Data is null)
        {
            return Result<(FileMetadata, RenderedSpeech)>.Fail(uploaded.Error ?? "Couldn't store the announcement.");
        }

        return Result<(FileMetadata, RenderedSpeech)>.Ok((uploaded.Data, rendered.Data));
    }

    // A rendered announcement's file is only ever the clip's own, so it can go as soon as the clip
    // lets go of it. Failing to delete it only leaves an unused hidden file, so it's just logged.
    private async Task DeleteRenderAsync(Guid? fileId)
    {
        if (fileId is not Guid id)
        {
            return;
        }

        try
        {
            Result<bool> deleted = await fileService.DeleteFileAsync(id, CancellationToken.None);
            if (!deleted.IsSuccess)
            {
                logger.LogWarning("Couldn't delete the old announcement audio {FileId}: {Error}", id, deleted.Error);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't delete the old announcement audio {FileId}", id);
        }
    }

    private static string NotYoursError(int? locationId) => locationId is null
        ? "Only an admin can manage clips for every location."
        : "You can only manage clips for your own location.";

    private static bool IsRecentEnough(string? reportedVersion) =>
        ClientVersionFormat.TryNormalize(reportedVersion, out string version)
        && ClientVersionFormat.Compare(version, AudioClipFormats.MinimumClientVersion) >= 0;
}
