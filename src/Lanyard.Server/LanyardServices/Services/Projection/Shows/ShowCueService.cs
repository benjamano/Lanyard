using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

/// <param name="KioskId">For a DMX scene, the kiosk it belongs to.</param>
/// <param name="IsDeleted">Only listed because a cue still uses it.</param>
public sealed record CueItem(Guid Id, string Name, Guid? KioskId = null, bool IsDeleted = false);

/// <summary>What cues can be set to in one company, by name.</summary>
public sealed record ShowCueOptions(
    IReadOnlyList<CueItem> Kiosks, IReadOnlyList<CueItem> DmxScenes, IReadOnlyList<CueItem> Clips, IReadOnlyList<CueItem> Playlists)
{
    public static readonly ShowCueOptions Empty = new([], [], [], []);

    public IReadOnlyList<CueItem> For(SceneCueKind kind) => kind switch
    {
        SceneCueKind.Lights => DmxScenes,
        SceneCueKind.Clip => Clips,
        _ => Playlists,
    };
}

/// <summary>Scene cues for the signed-in person's own company: what they can use, and trying one out.</summary>
public interface IShowCueService
{
    /// <param name="cues">Cues already made, whose deleted items are listed too, so they can be named.</param>
    Task<Result<ShowCueOptions>> GetOptionsAsync(IEnumerable<SceneCue> cues);

    /// <summary>
    /// Runs a cue now. Lights go back after a few seconds. A cue for "the kiosk showing the scene"
    /// runs wherever the show is playing.
    /// </summary>
    Task<Result<bool>> TestCueAsync(Guid showId, SceneCue cue);

    /// <summary>Names of the shows with a cue that uses a DMX scene, clip or playlist, published or not.</summary>
    Task<Result<IReadOnlyList<string>>> GetShowsUsingAsync(SceneCueKind kind, Guid itemId);
}

public sealed class ShowCueService(
    IDbContextFactory<ApplicationDbContext> factory,
    ISceneCueService cues,
    IProjectionProgramRunnerService runner,
    ILogger<ShowCueService> logger) : IShowCueService
{
    public async Task<Result<ShowCueOptions>> GetOptionsAsync(IEnumerable<SceneCue> used)
    {
        try
        {
            HashSet<Guid> inUse = [.. used.Select(c => c.ItemId).OfType<Guid>()];
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<CueItem> kiosks = await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosks by name, to choose where a scene cue happens")
                .TagWithCallSite()
                .OrderBy(c => c.Name)
                .Select(c => new CueItem(c.Id, c.Name, null, false))
                .ToListAsync();

            List<CueItem> scenes = await ctx.DmxScenes
                .AsNoTracking()
                .TagWith("DMX scenes a cue can run, with deleted ones that cues still use")
                .TagWithCallSite()
                .Where(s => s.IsActive || inUse.Contains(s.Id))
                .OrderBy(s => s.Name)
                .Select(s => new CueItem(s.Id, s.Name, s.ClientId, !s.IsActive))
                .ToListAsync();

            List<CueItem> clips = await ctx.AudioClips
                .AsNoTracking()
                .TagWith("Audio clips a cue can play, with deleted ones that cues still use")
                .TagWithCallSite()
                .Where(c => c.DeleteDate == null || inUse.Contains(c.Id))
                .OrderBy(c => c.Name)
                .Select(c => new CueItem(c.Id, c.Name, null, c.DeleteDate != null))
                .ToListAsync();

            List<CueItem> playlists = await ctx.Playlists
                .AsNoTracking()
                .TagWith("Playlists a cue can play, with deleted ones that cues still use")
                .TagWithCallSite()
                .Where(p => p.DeleteDate == null || inUse.Contains(p.Id))
                .OrderBy(p => p.Name)
                .Select(p => new CueItem(p.Id, p.Name, null, p.DeleteDate != null))
                .ToListAsync();

            return Result<ShowCueOptions>.Ok(new ShowCueOptions(kiosks, scenes, clips, playlists));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't load what scene cues can use");
            return Result<ShowCueOptions>.Fail("Couldn't load the lights, clips and playlists.");
        }
    }

    public async Task<Result<bool>> TestCueAsync(Guid showId, SceneCue cue)
    {
        try
        {
            if (ShowValidator.ValidateCue(cue) is string incomplete)
            {
                return Result<bool>.Fail($"{char.ToUpperInvariant(incomplete[0])}{incomplete[1..]}");
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<Guid> kiosks = cue.KioskId is Guid named
                ? [named]
                : [.. runner.GetRunningStates().Where(r => r.ProgramId == showId).Select(r => r.ClientId).Distinct()];

            // Only the person's own company's kiosks: the runner knows everyone's.
            var own = await ctx.Clients
                .AsNoTracking()
                .TagWith("The caller's own kiosks among those a cue would be tested on")
                .TagWithCallSite()
                .Where(c => kiosks.Contains(c.Id))
                .Select(c => new { c.Id, c.CompanyId })
                .ToListAsync();

            if (own.Count == 0)
            {
                return Result<bool>.Fail(cue.KioskId is null
                    ? "No screen is playing this show. Play it on a screen first, or choose a kiosk for the cue."
                    : "That kiosk isn't available.");
            }

            foreach (var kiosk in own)
            {
                // The DMX scene, clip or playlist is checked against the same company as it runs.
                Result<bool> tested = await cues.TestAsync(cue, kiosk.Id, kiosk.CompanyId);

                if (!tested.IsSuccess)
                {
                    return tested;
                }
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't test a cue of show {ShowId}", showId);
            return Result<bool>.Fail("The cue couldn't be tested.");
        }
    }

    public async Task<Result<IReadOnlyList<string>>> GetShowsUsingAsync(SceneCueKind kind, Guid itemId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            string id = itemId.ToString();

            // Cheap text filter in SQL, then an exact read of each candidate's cues.
            var candidates = await ctx.ShowScenes
                .AsNoTracking()
                .TagWith("Scenes of live shows whose cues may use an item, to list the shows using it")
                .TagWithCallSite()
                .Where(s => s.IsActive && s.CuesJson != null && s.CuesJson.Contains(id)
                    && s.ShowRevision!.IsActive && s.ShowRevision.State != ShowRevisionState.Superseded && s.ShowRevision.ProjectionProgram!.IsActive)
                .Select(s => new { s.CuesJson, s.ShowRevision!.ProjectionProgram!.Name })
                .ToListAsync();

            return Result<IReadOnlyList<string>>.Ok([.. candidates
                .Where(c => SceneCues.Parse(c.CuesJson).Any(x => x.Kind == kind && x.ItemId == itemId))
                .Select(c => c.Name)
                .Distinct()
                .Order()]);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't find the shows using {Kind} {ItemId}", kind, itemId);
            return Result<IReadOnlyList<string>>.Fail("Couldn't check which shows use it.");
        }
    }
}
