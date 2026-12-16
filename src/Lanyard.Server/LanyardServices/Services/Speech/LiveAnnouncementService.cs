using System.Collections.Concurrent;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Speech;

/// <summary>Typed on the Announce page and spoken straight away, with no clip saved.</summary>
/// <param name="VoicePresetId">A preset to speak with; when null, <paramref name="Voice"/> is used.</param>
public sealed record LiveAnnouncement(string Text, SpeechVoiceSettings Voice, Guid? VoicePresetId, IReadOnlyCollection<Guid> ClientIds);

/// <summary>
/// Live announcements: the same people who can play clips (Admin, Manager, CanPlayAudioClips) type
/// words and they're spoken on kiosks at their location (an Admin's anywhere). The words are kept on
/// the play for 30 days so managers can see who said what.
/// </summary>
public interface ILiveAnnouncementService
{
    Task<Result<List<AudioClipKioskOutcome>>> SpeakNowAsync(LocationScope scope, LiveAnnouncement announcement, string userId, CancellationToken ct = default);
}

public sealed class LiveAnnouncementService(
    IDbContextFactory<ApplicationDbContext> factory,
    IAudioClipPlaybackService playback,
    ISpeechRenderService speech,
    ISecurityService securityService,
    TimeProvider timeProvider,
    ILogger<LiveAnnouncementService> logger) : ILiveAnnouncementService
{
    public const int MaxLength = AudioClipPlay.AnnouncementTextMaxLength;

    // One announcement per person every few seconds, so a double tap or a stuck button can't
    // flood the speakers. Process-wide: the service is scoped, the limit isn't.
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(5);
    private static readonly ConcurrentDictionary<string, DateTime> LastSpokenUtc = new();

    public async Task<Result<List<AudioClipKioskOutcome>>> SpeakNowAsync(LocationScope scope, LiveAnnouncement announcement, string userId, CancellationToken ct = default)
    {
        try
        {
            if (!scope.IsAdmin && !scope.IsManager && !await securityService.IsCurrentUserInRoleAsync(AudioClipRoles.CanPlayAudioClips))
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("You don't have permission to make announcements.");
            }

            if (scope.CompanyId is not int companyId)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Couldn't work out which company you're signed in to.");
            }

            string text = SpeechRenderService.Clean(announcement.Text);

            if (text.Length > MaxLength)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail($"Live announcements can be at most {MaxLength} characters.");
            }

            if (SpeechTemplate.HasParts(text))
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Live parts like {party.child-name} only work in saved announcements on Audio Clips.");
            }

            // Claimed here, before anything is awaited, so two taps at once can't both get through.
            DateTime now = timeProvider.GetUtcNow().UtcDateTime;
            if (!TryClaim(userId, now))
            {
                return Result<List<AudioClipKioskOutcome>>.Fail("Give the last announcement a moment to finish first.");
            }

            Result<List<AudioClipKioskOutcome>> result = await SpeakAsync(scope, announcement, text, companyId, userId, ct);

            // Nothing was spoken, so there's nothing to wait for.
            if (!result.IsSuccess || result.Data?.Any(o => o.Status == AudioClipPlayStatus.Sent) != true)
            {
                Release(userId, now);
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to make a live announcement");
            return Result<List<AudioClipKioskOutcome>>.Fail($"Failed to make the announcement: {ex.Message}");
        }
    }

    private async Task<Result<List<AudioClipKioskOutcome>>> SpeakAsync(LocationScope scope, LiveAnnouncement announcement, string text, int companyId, string userId, CancellationToken ct)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            // An Admin can speak on any kiosk in the company; anyone else only at their location.
            IQueryable<Client> kiosks = ctx.Clients
                .TagWith("Kiosks at a location that the user may announce on (all in the company for an Admin)")
                .TagWithCallSite()
                .Where(x => x.LocationId != null);
            if (!scope.IsAdmin)
            {
                kiosks = kiosks.Where(x => x.LocationId == scope.LocationId);
            }

            List<Guid> wanted = announcement.ClientIds.Distinct().ToList();
            List<Guid> allowed = await kiosks.AsNoTracking().TagWithCallSite().Where(x => wanted.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);

            if (wanted.Count == 0 || allowed.Count != wanted.Count)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail(wanted.Count == 0
                    ? "Choose at least one kiosk."
                    : "You can only make announcements on the kiosks at your own location.");
            }

            SpeechVoiceSettings voice = announcement.Voice with { Effects = null };

            if (announcement.VoicePresetId is Guid presetId)
            {
                VoicePreset? preset = await ctx.VoicePresets
                    .AsNoTracking()
                    .TagWith("The voice preset chosen for a live announcement")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.Id == presetId && x.DeleteDate == null
                        && (scope.IsAdmin || x.LocationId == null || x.LocationId == scope.LocationId), ct);

                if (preset is null)
                {
                    return Result<List<AudioClipKioskOutcome>>.Fail("That voice preset no longer exists.");
                }

                voice = new SpeechVoiceSettings(preset.VoiceId, preset.Rate, preset.Pitch, SpeechEffectCatalogue.Parse(preset.EffectsJson));
            }

            Result<RenderedSpeech> rendered = await speech.RenderAsync(text, voice, ct);
            if (!rendered.IsSuccess || rendered.Data is null)
            {
                return Result<List<AudioClipKioskOutcome>>.Fail(rendered.Error ?? "Couldn't speak that.");
            }

            logger.LogInformation("User {UserId} made a live announcement on {Count} kiosks", userId, allowed.Count);

            return await playback.PlayLiveAsync(new LiveAnnouncementRequest(allowed, companyId, userId, text, rendered.Data), ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to make a live announcement");
            return Result<List<AudioClipKioskOutcome>>.Fail($"Failed to make the announcement: {ex.Message}");
        }
    }

    // Atomic: a claim only succeeds if nobody claimed within the gap, even with two at once.
    private static bool TryClaim(string userId, DateTime now)
    {
        while (true)
        {
            if (!LastSpokenUtc.TryGetValue(userId, out DateTime last))
            {
                if (LastSpokenUtc.TryAdd(userId, now))
                {
                    return true;
                }

                continue;
            }

            if (now - last < MinimumGap)
            {
                return false;
            }

            if (LastSpokenUtc.TryUpdate(userId, now, last))
            {
                return true;
            }
        }
    }

    private static void Release(string userId, DateTime claimedAt) =>
        LastSpokenUtc.TryRemove(new KeyValuePair<string, DateTime>(userId, claimedAt));

    // Tests run in one process; this lets each start without another's limit.
    public static void ResetRateLimitForTests() => LastSpokenUtc.Clear();
}
