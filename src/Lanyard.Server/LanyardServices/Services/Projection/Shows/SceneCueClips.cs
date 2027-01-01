using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>
/// Which audio clips published shows play on which kiosks, so they can be downloaded ahead. A cue
/// for "the kiosk showing the scene" counts for the kiosks whose screens are set to the show.
/// </summary>
public static class SceneCueClips
{
    /// <summary>The clips shows play on one kiosk. The caller checks the clips are the company's own.</summary>
    public static async Task<HashSet<Guid>> ForKioskAsync(ApplicationDbContext ctx, Guid kiosk, int companyId)
    {
        List<(Guid ShowId, SceneCue Cue)> cues = await PublishedClipCuesAsync(ctx, companyId, null);

        if (cues.Count == 0)
        {
            return [];
        }

        HashSet<Guid> shows = [.. await ctx.ClientProjectionSettings
            .AsNoTracking()
            .TagWith("The shows one kiosk's screens are set to, to find the clips they play")
            .TagWithCallSite()
            .Where(s => s.ClientId == kiosk && s.IsActive)
            .Select(s => new { s.ProjectionProgramId, Slots = s.ScheduleSlots.Where(x => x.IsActive).Select(x => x.ProjectionProgramId).ToList() })
            .ToListAsync() is { } set ? set.SelectMany(s => s.Slots.Append(s.ProjectionProgramId)) : []];

        return [.. cues.Where(c => c.Cue.KioskId is Guid named ? named == kiosk : shows.Contains(c.ShowId)).Select(c => c.Cue.ItemId!.Value)];
    }

    /// <summary>The kiosks a show's clips play on.</summary>
    public static async Task<HashSet<Guid>> KiosksForAsync(ApplicationDbContext ctx, Guid showId)
    {
        List<(Guid ShowId, SceneCue Cue)> cues = await PublishedClipCuesAsync(ctx, null, showId);
        HashSet<Guid> kiosks = [.. cues.Select(c => c.Cue.KioskId).OfType<Guid>()];

        if (cues.Any(c => c.Cue.KioskId is null))
        {
            kiosks.UnionWith(await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("The kiosks with a screen set to one show, to send them its audio clips ahead")
                .TagWithCallSite()
                .Where(s => s.IsActive && (s.ProjectionProgramId == showId || s.ScheduleSlots.Any(x => x.IsActive && x.ProjectionProgramId == showId)))
                .Select(s => s.ClientId)
                .Distinct()
                .ToListAsync());
        }

        return kiosks;
    }

    private static async Task<List<(Guid ShowId, SceneCue Cue)>> PublishedClipCuesAsync(ApplicationDbContext ctx, int? companyId, Guid? showId)
    {
        // The cues are JSON, so they're read here; few scenes have any.
        var scenes = await ctx.ShowScenes
            .AsNoTracking()
            .TagWith("Scenes of published shows that have cues, to find the audio clips they play")
            .TagWithCallSite()
            .Where(s => s.IsActive && s.CuesJson != null
                && s.ShowRevision!.IsActive && s.ShowRevision.State == ShowRevisionState.Published && s.ShowRevision.ProjectionProgram!.IsActive
                && (companyId == null || s.ShowRevision.ProjectionProgram.CompanyId == companyId)
                && (showId == null || s.ShowRevision.ProjectionProgramId == showId))
            .Select(s => new { s.ShowRevision!.ProjectionProgramId, s.CuesJson })
            .ToListAsync();

        return [.. scenes.SelectMany(s => SceneCues.Parse(s.CuesJson)
            .Where(c => c is { Kind: SceneCueKind.Clip, ItemId: not null })
            .Select(c => (s.ProjectionProgramId, c)))];
    }
}
