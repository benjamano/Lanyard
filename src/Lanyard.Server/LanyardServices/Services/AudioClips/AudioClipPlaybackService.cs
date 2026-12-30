using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Application.Services.Speech;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.AudioClips;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Lanyard.Application.Services.AudioClips;

public class AudioClipPlaybackService(
    ISystemDbContextFactory contextFactory,
    IHubContext<SignalRControlHub> hubContext,
    TimeProvider timeProvider,
    ILogger<AudioClipPlaybackService> logger,
    IProjectionBindingResolver? bindings = null,
    ISpeechRenderService? speech = null,
    ILiveSpeechStore? liveSpeech = null) : IAudioClipPlaybackService
{
    // A live announcement taking longer than this to fill in and speak plays its fallback instead:
    // an automation moment ("2 minutes left") won't wait.
    private static readonly TimeSpan LiveRenderTimeout = TimeSpan.FromSeconds(10);

    private const int ErrorMaxLength = 500;

    private readonly ConcurrentDictionary<Guid, AudioClipNowPlaying> _nowPlaying = new();

    public event Action<Guid>? OnClipPlaybackChanged;

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<Result<List<AudioClipKioskOutcome>>> PlayAsync(AudioClipPlayRequest request, CancellationToken ct = default)
    {
        try
        {
            List<Guid> clientIds = request.ClientIds.Distinct().ToList();

            if (clientIds.Count == 0)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Choose at least one kiosk.");
            }

            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync(ct);

            // Every play goes through here (Play button, schedules, automation rules), so this is
            // the one place a company without audio clips is stopped.
            if (!await CompanyFeatureQueries.IsEnabledForCompanyAsync(ctx, request.CompanyId, CompanyFeature.AudioClips, ct))
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Audio clips aren't switched on for this company.");
            }

            // The system context sees every company, so the company is checked by hand throughout.
            AudioClip? clip = await ctx.AudioClips
                .AsNoTracking()
                .TagWith("The clip to play with its file, location and voice, company checked by hand")
                .TagWithCallSite()
                .Include(x => x.FileMetadata)
                .Include(x => x.Location)
                .Include(x => x.VoicePreset)
                .FirstOrDefaultAsync(x => x.Id == request.ClipId && x.CompanyId == request.CompanyId && x.DeleteDate == null, ct);

            if (clip is null)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Audio clip not found.");
            }

            string? extension = clip.FileMetadata is { IsActive: true } file ? AudioClipFormats.ExtensionOf(file.FileName) : null;

            if (extension is null)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("This clip's audio file is missing or isn't a format kiosks can play.");
            }

            var kiosks = await ctx.Clients
                .AsNoTracking()
                .TagWith("Target kiosks of a clip play request with their connection and version")
                .TagWithCallSite()
                .Where(x => clientIds.Contains(x.Id) && x.CompanyId == request.CompanyId)
                .Select(x => new { x.Id, x.Name, x.LocationId, x.MostRecentConnectionId, x.ReportedClientVersion, x.PartyRoom })
                .ToListAsync(ct);

            // Switches are per location: a kiosk at a location without audio clips is refused.
            HashSet<int> clipLocationIds = await CompanyFeatureQueries.GetEnabledLocationIdsAsync(ctx, CompanyFeature.AudioClips, ct);

            DateTime utcNow = UtcNow;
            List<AudioClipKioskOutcome> outcomes = [];
            List<(AudioClipPlay Play, string ConnectionId, string ClientName, string? Version, int? LocationId, string? PartyRoom)> toSend = [];

            foreach (Guid clientId in clientIds.Where(id => kiosks.All(k => k.Id != id)))
            {
                outcomes.Add(new AudioClipKioskOutcome(clientId, "Unknown kiosk", AudioClipPlayStatus.Failed, "Kiosk not found.", null));
            }

            foreach (var kiosk in kiosks)
            {
                AudioClipPlay play = new()
                {
                    Id = Guid.NewGuid(),
                    CompanyId = request.CompanyId,
                    AudioClipId = clip.Id,
                    ClientId = kiosk.Id,
                    Source = request.Source,
                    TriggeredByUserId = request.TriggeredByUserId,
                    AudioClipScheduleId = request.ScheduleId,
                    RequestedAtUtc = utcNow
                };

                if (clip.LocationId is int clipLocationId && kiosk.LocationId != clipLocationId)
                {
                    play.Status = AudioClipPlayStatus.Failed;
                    play.Error = $"This clip only plays at {clip.Location?.Name ?? "its own location"}.";
                }
                else if (kiosk.LocationId is int kioskLocationId && !clipLocationIds.Contains(kioskLocationId))
                {
                    play.Status = AudioClipPlayStatus.Failed;
                    play.Error = "Audio clips aren't switched on for this kiosk's location.";
                }
                else if (!IsRecentEnough(kiosk.ReportedClientVersion))
                {
                    play.Status = AudioClipPlayStatus.OutdatedKiosk;
                    play.Error = $"Needs kiosk version {AudioClipFormats.MinimumClientVersion} or later.";
                }
                else if (!IsConnected(kiosk.MostRecentConnectionId))
                {
                    play.Status = AudioClipPlayStatus.Offline;
                    play.Error = "Kiosk isn't connected.";
                }
                else
                {
                    play.Status = AudioClipPlayStatus.Sent;
                    toSend.Add((play, kiosk.MostRecentConnectionId!, kiosk.Name, kiosk.ReportedClientVersion, kiosk.LocationId, kiosk.PartyRoom));
                }

                if (play.Status != AudioClipPlayStatus.Sent)
                {
                    play.FinishedAtUtc = utcNow;
                    outcomes.Add(new AudioClipKioskOutcome(kiosk.Id, kiosk.Name, play.Status, play.Error, play.Id));
                }

                ctx.AudioClipPlays.Add(play);
            }

            // Saved before sending, so a kiosk that reports back straight away finds its play.
            await ctx.SaveChangesAsync(ct);

            bool isLive = clip.Kind == AudioClipKind.Speech && SpeechTemplate.HasParts(clip.SpeechText);

            // Filled in for each kiosk's room and game, all at once before anything is sent, so the
            // kiosks speak together rather than one render after another. A kiosk without one (too
            // old, a part with nothing to say, a slow render) plays the stored fallback.
            Dictionary<Guid, (string Id, double Seconds)> liveRenders = [];

            if (isLive)
            {
                var renders = await Task.WhenAll(toSend
                    .Where(x => SupportsLive(x.Version))
                    .Select(async x => (x.Play.ClientId, Render: await RenderLiveAsync(clip, x.Play.ClientId, x.LocationId, x.PartyRoom, request.GameClientId, ct))));

                foreach ((Guid clientId, (string Id, double Seconds)? render) in renders)
                {
                    if (render is (string id, double seconds))
                    {
                        liveRenders[clientId] = (id, seconds);
                    }
                }
            }

            foreach ((AudioClipPlay play, string connectionId, string clientName, string? version, int? locationId, string? partyRoom) in toSend)
            {
                AudioClipPlayCommand command = ToCommand(clip, play.Id, extension);

                if (liveRenders.TryGetValue(play.ClientId, out (string Id, double Seconds) live))
                {
                    command.FallbackContentVersion = command.ContentVersion;
                    command.FallbackFileExtension = command.FileExtension;
                    command.ContentVersion = live.Id;
                    command.FileExtension = ".wav";
                    command.DurationSeconds = live.Seconds;
                    command.DoNotCache = true;
                    command.StreamPath = $"audioclips/{clip.Id}/live/{live.Id}";
                }

                // Replaces whatever the kiosk was playing: a new clip cuts the old one off, and the
                // kiosk reports that play as stopped.
                AudioClipNowPlaying nowPlaying = new(play.Id, clip.Id, clip.Name, AudioClipPlayStatus.Sent, utcNow);
                _nowPlaying[play.ClientId] = nowPlaying;

                try
                {
                    logger.LogInformation("Dispatching {Method} for clip {ClipId} to client {ClientId} (connection {ConnectionId}), play {PlayId}",
                        ClientHubMethods.PlayAudioClip, clip.Id, play.ClientId, connectionId, play.Id);

                    await hubContext.Clients.Client(connectionId).SendAsync(ClientHubMethods.PlayAudioClip, command, ct);

                    outcomes.Add(new AudioClipKioskOutcome(play.ClientId, clientName, AudioClipPlayStatus.Sent, null, play.Id));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Failed to send clip {ClipId} to client {ClientId}", clip.Id, play.ClientId);

                    _nowPlaying.TryRemove(new KeyValuePair<Guid, AudioClipNowPlaying>(play.ClientId, nowPlaying));

                    play.Status = AudioClipPlayStatus.Failed;
                    play.Error = Truncate($"Couldn't reach the kiosk: {ex.Message}");
                    play.FinishedAtUtc = UtcNow;
                    await ctx.SaveChangesAsync(CancellationToken.None);

                    outcomes.Add(new AudioClipKioskOutcome(play.ClientId, clientName, AudioClipPlayStatus.Failed, play.Error, play.Id));
                }

                OnClipPlaybackChanged?.Invoke(play.ClientId);
            }

            logger.LogInformation("Audio clip {ClipId} played on {Sent} of {Requested} kiosks ({Source})",
                clip.Id, outcomes.Count(x => x.Status == AudioClipPlayStatus.Sent), clientIds.Count, request.Source);

            return Result<List<AudioClipKioskOutcome>>.Ok(outcomes);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to play audio clip {ClipId}", request.ClipId);
            return Result<List<AudioClipKioskOutcome>>.Fail($"Failed to play the clip: {ex.Message}");
        }
    }

    public async Task<Result<List<AudioClipKioskOutcome>>> PlayLiveAsync(LiveAnnouncementRequest request, CancellationToken ct = default)
    {
        try
        {
            List<Guid> clientIds = request.ClientIds.Distinct().ToList();

            if (clientIds.Count == 0)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Choose at least one kiosk.");
            }

            if (liveSpeech is null)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Live announcements aren't available on this server.");
            }

            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync(ct);

            if (!await CompanyFeatureQueries.IsEnabledForCompanyAsync(ctx, request.CompanyId, CompanyFeature.AudioClips, ct))
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Audio clips aren't switched on for this company.");
            }

            var kiosks = await ctx.Clients
                .AsNoTracking()
                .TagWith("Target kiosks of a live announcement with their connection and version")
                .TagWithCallSite()
                .Where(x => clientIds.Contains(x.Id) && x.CompanyId == request.CompanyId)
                .Select(x => new { x.Id, x.Name, x.LocationId, x.MostRecentConnectionId, x.ReportedClientVersion })
                .ToListAsync(ct);

            HashSet<int> enabledLocationIds = await CompanyFeatureQueries.GetEnabledLocationIdsAsync(ctx, CompanyFeature.AudioClips, ct);

            // One copy in memory for every kiosk this time; it's gone in ten minutes at most.
            string liveId = liveSpeech.Add(Guid.Empty, request.CompanyId, request.Speech);
            string words = request.Text.Length <= AudioClipPlay.AnnouncementTextMaxLength ? request.Text : request.Text[..AudioClipPlay.AnnouncementTextMaxLength];

            DateTime utcNow = UtcNow;
            List<AudioClipKioskOutcome> outcomes = [];
            List<(AudioClipPlay Play, string ConnectionId, string ClientName)> toSend = [];

            foreach (Guid clientId in clientIds.Where(id => kiosks.All(k => k.Id != id)))
            {
                outcomes.Add(new AudioClipKioskOutcome(clientId, "Unknown kiosk", AudioClipPlayStatus.Failed, "Kiosk not found.", null));
            }

            foreach (var kiosk in kiosks)
            {
                AudioClipPlay play = new()
                {
                    Id = Guid.NewGuid(),
                    CompanyId = request.CompanyId,
                    AudioClipId = null,
                    ClientId = kiosk.Id,
                    Source = AudioClipPlaySource.Live,
                    TriggeredByUserId = request.TriggeredByUserId,
                    AnnouncementText = words,
                    RequestedAtUtc = utcNow
                };

                if (kiosk.LocationId is int kioskLocationId && !enabledLocationIds.Contains(kioskLocationId))
                {
                    play.Status = AudioClipPlayStatus.Failed;
                    play.Error = "Audio clips aren't switched on for this kiosk's location.";
                }
                else if (!SupportsLive(kiosk.ReportedClientVersion))
                {
                    play.Status = AudioClipPlayStatus.OutdatedKiosk;
                    play.Error = $"Needs kiosk version {SpeechAnnouncementRules.MinimumLiveClientVersion} or later.";
                }
                else if (!IsConnected(kiosk.MostRecentConnectionId))
                {
                    play.Status = AudioClipPlayStatus.Offline;
                    play.Error = "Kiosk isn't connected.";
                }
                else
                {
                    play.Status = AudioClipPlayStatus.Sent;
                    toSend.Add((play, kiosk.MostRecentConnectionId!, kiosk.Name));
                }

                if (play.Status != AudioClipPlayStatus.Sent)
                {
                    play.FinishedAtUtc = utcNow;
                    outcomes.Add(new AudioClipKioskOutcome(kiosk.Id, kiosk.Name, play.Status, play.Error, play.Id));
                }

                ctx.AudioClipPlays.Add(play);
            }

            await ctx.SaveChangesAsync(ct);

            foreach ((AudioClipPlay play, string connectionId, string clientName) in toSend)
            {
                AudioClipPlayCommand command = new()
                {
                    PlayId = play.Id,
                    ClipId = Guid.Empty,
                    ContentVersion = liveId,
                    FileExtension = ".wav",
                    Name = "Announcement",
                    DurationSeconds = request.Speech.DurationSeconds,
                    Volume = 100,
                    DuckToPercent = AudioClipDefaults.DuckToPercent,
                    FadeDownMs = AudioClipDefaults.FadeDownMs,
                    FadeUpMs = AudioClipDefaults.FadeUpMs,
                    DoNotCache = true,
                    StreamPath = $"audioclips/live/{liveId}"
                };

                AudioClipNowPlaying nowPlaying = new(play.Id, Guid.Empty, "Live announcement", AudioClipPlayStatus.Sent, utcNow);
                _nowPlaying[play.ClientId] = nowPlaying;

                try
                {
                    logger.LogInformation("Dispatching {Method} for a live announcement to client {ClientId} (connection {ConnectionId}), play {PlayId}",
                        ClientHubMethods.PlayAudioClip, play.ClientId, connectionId, play.Id);

                    await hubContext.Clients.Client(connectionId).SendAsync(ClientHubMethods.PlayAudioClip, command, ct);

                    outcomes.Add(new AudioClipKioskOutcome(play.ClientId, clientName, AudioClipPlayStatus.Sent, null, play.Id));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Failed to send a live announcement to client {ClientId}", play.ClientId);

                    _nowPlaying.TryRemove(new KeyValuePair<Guid, AudioClipNowPlaying>(play.ClientId, nowPlaying));

                    play.Status = AudioClipPlayStatus.Failed;
                    play.Error = Truncate($"Couldn't reach the kiosk: {ex.Message}");
                    play.FinishedAtUtc = UtcNow;
                    await ctx.SaveChangesAsync(CancellationToken.None);

                    outcomes.Add(new AudioClipKioskOutcome(play.ClientId, clientName, AudioClipPlayStatus.Failed, play.Error, play.Id));
                }

                OnClipPlaybackChanged?.Invoke(play.ClientId);
            }

            logger.LogInformation("Live announcement by {UserId} played on {Sent} of {Requested} kiosks",
                request.TriggeredByUserId, outcomes.Count(x => x.Status == AudioClipPlayStatus.Sent), clientIds.Count);

            return Result<List<AudioClipKioskOutcome>>.Ok(outcomes);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to play a live announcement");
            return Result<List<AudioClipKioskOutcome>>.Fail($"Failed to make the announcement: {ex.Message}");
        }
    }

    public async Task<Result<bool>> StopAsync(Guid clientId, int companyId)
    {
        try
        {
            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            var kiosk = await ctx.Clients
                .AsNoTracking()
                .TagWith("Connection id of the kiosk whose clip is being stopped")
                .TagWithCallSite()
                .Where(x => x.Id == clientId && x.CompanyId == companyId)
                .Select(x => new { x.MostRecentConnectionId })
                .FirstOrDefaultAsync();

            if (kiosk is null)
            {
                return Result<bool>.Fail("Kiosk not found.");
            }

            if (!IsConnected(kiosk.MostRecentConnectionId))
            {
                return Result<bool>.Fail("Kiosk isn't connected.");
            }

            // Guid.Empty stops whatever is playing: after a server restart the kiosk may be
            // playing a clip this process never heard about.
            Guid playId = _nowPlaying.TryGetValue(clientId, out AudioClipNowPlaying? current) ? current.PlayId : Guid.Empty;

            logger.LogInformation("Dispatching {Method} to client {ClientId}, play {PlayId}", ClientHubMethods.StopAudioClip, clientId, playId);

            await hubContext.Clients.Client(kiosk.MostRecentConnectionId!).SendAsync(ClientHubMethods.StopAudioClip, playId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to stop the audio clip on client {ClientId}", clientId);
            return Result<bool>.Fail($"Failed to stop the clip: {ex.Message}");
        }
    }

    public async Task<Result<bool>> ReportFromClientAsync(Guid clientId, AudioClipPlaybackReport report)
    {
        try
        {
            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            AudioClipPlay? play = await ctx.AudioClipPlays
                .TagWith("The clip play a kiosk is reporting progress on")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == report.PlayId && x.ClientId == clientId);

            if (play is null)
            {
                logger.LogWarning("Client {ClientId} reported clip play {PlayId}, which wasn't sent to it; ignoring", clientId, report.PlayId);
                return Result<bool>.Ok(false);
            }

            // A late report can't bring a finished play back to life.
            if (IsFinal(play.Status))
            {
                return Result<bool>.Ok(false);
            }

            AudioClipPlayStatus status = ToPlayStatus(report.Status);

            play.Status = status;
            play.Error = report.Error is null ? null : Truncate(report.Error);

            if (IsFinal(status))
            {
                play.FinishedAtUtc = UtcNow;
            }

            await ctx.SaveChangesAsync();

            if (_nowPlaying.TryGetValue(clientId, out AudioClipNowPlaying? current) && current.PlayId == report.PlayId)
            {
                if (IsFinal(status))
                {
                    _nowPlaying.TryRemove(new KeyValuePair<Guid, AudioClipNowPlaying>(clientId, current));
                }
                else
                {
                    _nowPlaying.TryUpdate(clientId, current with { Status = status }, current);
                }
            }

            logger.LogInformation("Client {ClientId} reported clip play {PlayId}: {Status} {Error}", clientId, report.PlayId, status, play.Error);

            OnClipPlaybackChanged?.Invoke(clientId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record client {ClientId}'s report for clip play {PlayId}", clientId, report.PlayId);
            return Result<bool>.Fail($"Failed to record the report: {ex.Message}");
        }
    }

    public async Task PrefetchScheduledClipsAsync(Guid clientId, string connectionId)
    {
        try
        {
            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            var kiosk = await ctx.Clients
                .AsNoTracking()
                .TagWith("Location and version of a kiosk that just connected, for clip prefetch")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .Select(x => new { x.LocationId, x.CompanyId, x.ReportedClientVersion })
                .FirstOrDefaultAsync();

            if (kiosk?.LocationId is not int locationId || !IsRecentEnough(kiosk.ReportedClientVersion))
            {
                return;
            }

            if (!await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, locationId, CompanyFeature.AudioClips))
            {
                return;
            }

            List<AudioClipPlayCommand> commands = await PrefetchCommandsAsync(ctx, clientId, locationId, kiosk.CompanyId);

            if (commands.Count == 0)
            {
                return;
            }

            logger.LogInformation("Dispatching {Method} with {Count} clips to client {ClientId}", ClientHubMethods.PrefetchAudioClips, commands.Count, clientId);

            await hubContext.Clients.Client(connectionId).SendAsync(ClientHubMethods.PrefetchAudioClips, commands);
        }
        catch (Exception ex)
        {
            // Only an optimisation: the kiosk downloads a clip when it's played anyway.
            logger.LogWarning(ex, "Failed to send scheduled clips to client {ClientId} to download ahead", clientId);
        }
    }

    public async Task PrefetchScheduledClipsAsync(int locationId)
    {
        try
        {
            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            var kiosks = await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosks at a location to prefetch scheduled clips to")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId)
                .Select(x => new { x.Id, x.MostRecentConnectionId })
                .ToListAsync();

            foreach (var kiosk in kiosks.Where(x => IsConnected(x.MostRecentConnectionId)))
            {
                await PrefetchScheduledClipsAsync(kiosk.Id, kiosk.MostRecentConnectionId!);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send scheduled clips to the kiosks at location {LocationId}", locationId);
        }
    }

    public async Task PrefetchClipsForKioskAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            string? connectionId = await ctx.Clients
                .AsNoTracking()
                .TagWith("Current connection id of one kiosk, for clip prefetch")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .Select(x => x.MostRecentConnectionId)
                .FirstOrDefaultAsync();

            if (IsConnected(connectionId))
            {
                await PrefetchScheduledClipsAsync(clientId, connectionId!);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send clips to client {ClientId} to download ahead", clientId);
        }
    }

    // The clips a kiosk should already have when it's asked to play them: those scheduled at its
    // location, and those a show or an enabled automation rule plays on it. A rule fires on a moment in a
    // game ("2 minutes left"), so its clip mustn't wait for a download.
    private static async Task<List<AudioClipPlayCommand>> PrefetchCommandsAsync(ApplicationDbContext ctx, Guid clientId, int locationId, int companyId)
    {
        // The parameters are JSON, so they're read here; there are only a handful of rules.
        List<(string ActionType, string ParametersJson)> actions = (await ctx.AutomationRuleActions
            .AsNoTracking()
            .TagWith("Enabled automation actions that play audio clips, to find clips to prefetch")
            .TagWithCallSite()
            .Where(a => a.IsActive && a.ActionType == AutomationActionTypes.PlayAudioClip
                && a.AutomationRule!.IsActive && a.AutomationRule.IsEnabled && a.AutomationRule.CompanyId == companyId)
            .Select(a => new { a.ActionType, a.ParametersJson })
            .ToListAsync())
            .Select(a => (a.ActionType, a.ParametersJson))
            .ToList();

        HashSet<Guid> automated = [];

        foreach ((string actionType, string parametersJson) in actions)
        {
            if (AutomationActionTargets.TryRead(actionType, parametersJson, out AutomationActionTarget target) && target.ClientId == clientId)
            {
                automated.UnionWith(target.References.Where(r => r.Kind == AutomationActionTargetKind.AudioClip).Select(r => r.Id));
            }
        }

        automated.UnionWith(await SceneCueClips.ForKioskAsync(ctx, clientId, companyId));

        // The company check stays on the clips too: a rule's parameters are only text.
        List<AudioClip> clips = await ctx.AudioClips
            .AsNoTracking()
            .TagWith("Clips scheduled at or automated for a kiosk, to prefetch to it")
            .TagWithCallSite()
            .Include(x => x.FileMetadata)
            .Where(x => x.CompanyId == companyId && x.DeleteDate == null && x.FileMetadata!.IsActive
                && (x.LocationId == null || x.LocationId == locationId)
                && (automated.Contains(x.Id)
                    || ctx.AudioClipSchedules.Any(s => s.AudioClipId == x.Id && s.LocationId == locationId && s.IsEnabled && s.DeleteDate == null)))
            .ToListAsync();

        return clips
            .Where(x => x.FileMetadataId is not null && AudioClipFormats.ExtensionOf(x.FileMetadata?.FileName) is not null)
            .Select(x => ToCommand(x, Guid.Empty, AudioClipFormats.ExtensionOf(x.FileMetadata!.FileName)!))
            .ToList();
    }

    private async Task<(string Id, double Seconds)?> RenderLiveAsync(AudioClip clip, Guid clientId, int? locationId, string? partyRoom, Guid? gameClientId, CancellationToken ct)
    {
        if (bindings is null || speech is null || liveSpeech is null || clip.SpeechText is null)
        {
            return null;
        }

        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(LiveRenderTimeout);

            ProjectionBindingContext context = new(clip.CompanyId, locationId, clientId, UtcNow, partyRoom, BindingPurpose.Speech, gameClientId);

            string? text = await SpeechTemplate.FillAsync(clip.SpeechText, key => bindings.ResolveTextAsync(key, context, timeout.Token));

            if (text is null)
            {
                logger.LogInformation("Live announcement {ClipId} has a part with nothing to say for client {ClientId}; playing its fallback", clip.Id, clientId);
                return null;
            }

            // A long part ("Happy 7th birthday, Ava!") can push the words past the limit; cut at a
            // word rather than refuse and always say the fallback.
            text = TrimToLimit(text);

            // The preset's settings, as for the stored audio, so live and fallback sound the same;
            // checked to be the clip's company, since this context sees every company.
            SpeechVoiceSettings voice = clip.VoicePreset is { } preset && preset.CompanyId == clip.CompanyId
                ? new SpeechVoiceSettings(preset.VoiceId, preset.Rate, preset.Pitch, SpeechEffectCatalogue.Parse(preset.EffectsJson))
                : new SpeechVoiceSettings(clip.SpeechVoiceId ?? SpeechVoiceCatalogue.DefaultVoiceId, clip.SpeechRate ?? 1.0, clip.SpeechPitch ?? 0);

            Result<RenderedSpeech> rendered = await speech.RenderAsync(text, voice, timeout.Token).WaitAsync(LiveRenderTimeout, ct);

            if (!rendered.IsSuccess || rendered.Data is null)
            {
                logger.LogWarning("Couldn't speak live announcement {ClipId} for client {ClientId}; playing its fallback: {Error}", clip.Id, clientId, rendered.Error);
                return null;
            }

            return (liveSpeech.Add(clip.Id, clip.CompanyId, rendered.Data), rendered.Data.DurationSeconds);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Live announcement {ClipId} took too long for client {ClientId}; playing its fallback", clip.Id, clientId);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Live announcement {ClipId} failed for client {ClientId}; playing its fallback", clip.Id, clientId);
            return null;
        }
    }

    private static string TrimToLimit(string text)
    {
        if (text.Length <= SpeechRules.MaxTextLength)
        {
            return text;
        }

        int cut = text.LastIndexOf(' ', SpeechRules.MaxTextLength - 1);
        return text[..(cut > 0 ? cut : SpeechRules.MaxTextLength)];
    }

    private static bool SupportsLive(string? reportedVersion) =>
        ClientVersionFormat.TryNormalize(reportedVersion, out string version)
        && ClientVersionFormat.Compare(version, SpeechAnnouncementRules.MinimumLiveClientVersion) >= 0;

    private static AudioClipPlayCommand ToCommand(AudioClip clip, Guid playId, string extension) => new()
    {
        PlayId = playId,
        ClipId = clip.Id,
        ContentVersion = clip.FileMetadataId!.Value.ToString("N"),
        FileExtension = extension,
        Name = clip.Name,
        DurationSeconds = clip.DurationSeconds,
        Volume = Math.Clamp(clip.Volume, 0, 100),
        DuckToPercent = Math.Clamp(clip.EffectiveDuckToPercent, 0, 100),
        FadeDownMs = Math.Max(0, clip.EffectiveFadeDownMs),
        FadeUpMs = Math.Max(0, clip.EffectiveFadeUpMs)
    };

    public AudioClipNowPlaying? GetNowPlaying(Guid clientId) =>
        _nowPlaying.TryGetValue(clientId, out AudioClipNowPlaying? current) ? current : null;

    // SignalRControlHub.ConnectedIds is process-static, so tests override this, the same seam
    // MusicScheduleEngine gives its own tests.
    protected internal virtual bool IsConnected(string? connectionId) =>
        !string.IsNullOrEmpty(connectionId) && SignalRControlHub.ConnectedIds.Contains(connectionId);

    private static bool IsRecentEnough(string? reportedVersion) =>
        ClientVersionFormat.TryNormalize(reportedVersion, out string version)
        && ClientVersionFormat.Compare(version, AudioClipFormats.MinimumClientVersion) >= 0;

    private static bool IsFinal(AudioClipPlayStatus status) => status is
        AudioClipPlayStatus.Finished or AudioClipPlayStatus.Stopped or AudioClipPlayStatus.Failed
        or AudioClipPlayStatus.Offline or AudioClipPlayStatus.OutdatedKiosk;

    private static AudioClipPlayStatus ToPlayStatus(AudioClipPlaybackStatus status) => status switch
    {
        AudioClipPlaybackStatus.Preparing => AudioClipPlayStatus.Preparing,
        AudioClipPlaybackStatus.Playing => AudioClipPlayStatus.Playing,
        AudioClipPlaybackStatus.Finished => AudioClipPlayStatus.Finished,
        AudioClipPlaybackStatus.Stopped => AudioClipPlayStatus.Stopped,
        _ => AudioClipPlayStatus.Failed
    };

    private static string Truncate(string value) => value.Length <= ErrorMaxLength ? value : value[..ErrorMaxLength];
}
