using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Speech;

/// <summary>What a person can set on a voice preset.</summary>
/// <param name="LocationId">Null for every location (Admin only); otherwise only there.</param>
public sealed record VoicePresetDetails(string Name, int? LocationId, string VoiceId, double Rate = 1.0, int Pitch = 0, IReadOnlyList<Lanyard.Shared.Audio.SpeechEffect>? Effects = null);

/// <summary>A preset as the presets list shows it, with how many announcements use it.</summary>
public sealed record VoicePresetSummary(VoicePreset Preset, int UsedBy);

/// <summary>
/// Saved voices for typed announcements ("Arena announcer", "Party host"). The same people who
/// manage clips manage presets: an Admin for company-wide ones, a location's Manager for that
/// location's. Changing a preset speaks every announcement that uses it again.
/// </summary>
public interface IVoicePresetService
{
    Task<Result<List<VoicePresetSummary>>> ListAsync(LocationScope scope);

    Task<Result<VoicePreset>> CreateAsync(LocationScope scope, VoicePresetDetails details, string userId);

    /// <summary>Saves the preset, then speaks the announcements that use it again if it sounds different.</summary>
    Task<Result<VoicePreset>> UpdateAsync(LocationScope scope, Guid presetId, VoicePresetDetails details, string userId, CancellationToken ct = default);

    /// <summary>Refused while any announcement uses the preset.</summary>
    Task<Result<bool>> DeleteAsync(LocationScope scope, Guid presetId);

    bool CanManage(LocationScope scope, int? locationId);
}

public sealed class VoicePresetService(
    IDbContextFactory<ApplicationDbContext> factory,
    IAudioClipService audioClips,
    ISpeechRenderService speech,
    ILogger<VoicePresetService> logger) : IVoicePresetService
{
    public bool CanManage(LocationScope scope, int? locationId) => audioClips.CanManage(scope, locationId);

    public async Task<Result<List<VoicePresetSummary>>> ListAsync(LocationScope scope)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            IQueryable<VoicePreset> presets = ctx.VoicePresets.Where(x => x.DeleteDate == null);

            // Everyone sees company-wide presets; a location's own are seen there (an Admin sees all).
            if (!scope.IsAdmin)
            {
                presets = presets.Where(x => x.LocationId == null || x.LocationId == scope.LocationId);
            }

            var rows = await presets
                .AsNoTracking()
                .TagWith("Voice presets with their locations and how many clips use each, for the presets list")
                .TagWithCallSite()
                .Include(x => x.Location)
                .OrderBy(x => x.Name)
                .Select(x => new
                {
                    Preset = x,
                    UsedBy = ctx.AudioClips.Count(c => c.VoicePresetId == x.Id && c.DeleteDate == null)
                })
                .ToListAsync();

            return Result<List<VoicePresetSummary>>.Ok(rows.Select(x => new VoicePresetSummary(x.Preset, x.UsedBy)).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to list voice presets");
            return Result<List<VoicePresetSummary>>.Fail($"Failed to load the voice presets: {ex.Message}");
        }
    }

    public async Task<Result<VoicePreset>> CreateAsync(LocationScope scope, VoicePresetDetails details, string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            string? error = await CheckAsync(ctx, scope, details);
            if (error is not null)
            {
                return Result<VoicePreset>.Fail(error);
            }

            VoicePreset preset = new()
            {
                Id = Guid.CreateVersion7(),
                CreateDate = DateTime.UtcNow,
                CreatedByUserId = userId
            };

            Apply(preset, details);

            ctx.VoicePresets.Add(preset);
            await ctx.SaveChangesAsync();

            logger.LogInformation("Voice preset {PresetId} added with voice {VoiceId}", preset.Id, preset.VoiceId);

            return Result<VoicePreset>.Ok(preset);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add a voice preset");
            return Result<VoicePreset>.Fail($"Failed to add the preset: {ex.Message}");
        }
    }

    public async Task<Result<VoicePreset>> UpdateAsync(LocationScope scope, Guid presetId, VoicePresetDetails details, string userId, CancellationToken ct = default)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            VoicePreset? preset = await ctx.VoicePresets
                .TagWith("Voice preset by id, tracked for the save")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == presetId && x.DeleteDate == null, ct);

            if (preset is null)
            {
                return Result<VoicePreset>.Fail("Voice preset not found.");
            }

            // Both where it is now and where it's moving to must be the caller's to manage.
            if (!CanManage(scope, preset.LocationId))
            {
                return Result<VoicePreset>.Fail(NotYoursError(preset.LocationId));
            }

            string? error = await CheckAsync(ctx, scope, details);
            if (error is not null)
            {
                return Result<VoicePreset>.Fail(error);
            }

            // Limiting a preset to one location mustn't strand announcements elsewhere that use it.
            if (details.LocationId is int only
                && await ctx.AudioClips
                    .TagWith("Whether announcements at other locations use this voice preset")
                    .TagWithCallSite()
                    .AnyAsync(c => c.VoicePresetId == presetId && c.DeleteDate == null && c.LocationId != only, ct))
            {
                return Result<VoicePreset>.Fail("Announcements at other locations use this preset, so it has to stay available everywhere.");
            }

            bool soundChanged = preset.VoiceId != details.VoiceId
                || Math.Abs(preset.Rate - details.Rate) > 0.001
                || preset.Pitch != details.Pitch
                || preset.EffectsJson != SpeechEffectCatalogue.Serialize(details.Effects ?? []);

            Apply(preset, details);
            preset.UpdateDate = DateTime.UtcNow;
            await ctx.SaveChangesAsync(ct);

            logger.LogInformation("Voice preset {PresetId} updated (sound changed: {SoundChanged})", preset.Id, soundChanged);

            // Always, not only when the sound changed: it skips announcements that already sound
            // like the preset, so saving again finishes a run that failed part way.
            Result<int> spoken = await audioClips.RerenderForPresetAsync(scope, preset.Id, userId, ct);
            if (!spoken.IsSuccess)
            {
                return Result<VoicePreset>.Fail($"The preset was saved, but {spoken.Error} Save again to try once more.");
            }

            return Result<VoicePreset>.Ok(preset);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update voice preset {PresetId}", presetId);
            return Result<VoicePreset>.Fail($"Failed to save the preset: {ex.Message}");
        }
    }

    public async Task<Result<bool>> DeleteAsync(LocationScope scope, Guid presetId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            VoicePreset? preset = await ctx.VoicePresets
                .TagWith("Voice preset by id, tracked so it can be deleted")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == presetId && x.DeleteDate == null);

            if (preset is null)
            {
                return Result<bool>.Fail("Voice preset not found.");
            }

            if (!CanManage(scope, preset.LocationId))
            {
                return Result<bool>.Fail(NotYoursError(preset.LocationId));
            }

            List<string> usedBy = await ctx.AudioClips
                .AsNoTracking()
                .TagWith("Names of the announcement clips that use the voice preset")
                .TagWithCallSite()
                .Where(c => c.VoicePresetId == presetId && c.DeleteDate == null)
                .OrderBy(c => c.Name)
                .Select(c => c.Name)
                .ToListAsync();

            if (usedBy.Count > 0)
            {
                string names = string.Join(", ", usedBy.Take(3).Select(n => $"\"{n}\"")) + (usedBy.Count > 3 ? $" and {usedBy.Count - 3} more" : string.Empty);
                return Result<bool>.Fail($"This preset is used by {names}. Choose another voice for them first.");
            }

            preset.DeleteDate = DateTime.UtcNow;
            await ctx.SaveChangesAsync();

            logger.LogInformation("Voice preset {PresetId} deleted", preset.Id);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete voice preset {PresetId}", presetId);
            return Result<bool>.Fail($"Failed to delete the preset: {ex.Message}");
        }
    }

    private async Task<string?> CheckAsync(ApplicationDbContext ctx, LocationScope scope, VoicePresetDetails details)
    {
        if (!CanManage(scope, details.LocationId))
        {
            return NotYoursError(details.LocationId);
        }

        string name = details.Name?.Trim() ?? string.Empty;

        if (name.Length == 0)
        {
            return "Give the preset a name.";
        }

        if (name.Length > VoicePreset.NameMaxLength)
        {
            return $"The name can be at most {VoicePreset.NameMaxLength} characters.";
        }

        IReadOnlyList<Lanyard.Shared.Audio.SpeechEffect> effects = details.Effects ?? [];

        if (effects.Count > 1)
        {
            return "A preset can have one effect.";
        }

        if (effects.Any(e => !Enum.IsDefined(e)))
        {
            return "Choose an effect from the list.";
        }

        if (!speech.ListVoices().Any(v => v.Id == details.VoiceId && v.IsInstalled))
        {
            return "That voice isn't installed on this server. Choose another.";
        }

        // The voice and its limits are checked the same way an announcement's are.
        string? voiceError = speech.Validate("a", new SpeechVoiceSettings(details.VoiceId, details.Rate, details.Pitch));
        if (voiceError is not null)
        {
            return voiceError;
        }

        if (details.LocationId is int locationId && !await ctx.Locations
            .TagWith("Whether the chosen location exists and is active")
            .TagWithCallSite()
            .AnyAsync(x => x.Id == locationId && x.IsActive))
        {
            return "That location doesn't exist.";
        }

        return null;
    }

    private static void Apply(VoicePreset preset, VoicePresetDetails details)
    {
        preset.Name = details.Name.Trim();
        preset.LocationId = details.LocationId;
        preset.Engine = SpeechVoiceCatalogue.Find(details.VoiceId)?.Engine ?? SpeechEngineKind.Piper;
        preset.VoiceId = details.VoiceId;
        preset.Rate = Math.Round(details.Rate, 2);
        preset.Pitch = details.Pitch;
        preset.EffectsJson = SpeechEffectCatalogue.Serialize(details.Effects ?? []);
    }

    private static string NotYoursError(int? locationId) => locationId is null
        ? "Only an admin can manage voice presets for every location."
        : "You can only manage voice presets for your own location.";
}
