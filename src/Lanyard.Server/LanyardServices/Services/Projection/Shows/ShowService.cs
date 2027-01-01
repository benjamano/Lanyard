using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>A show with its draft and the revision screens are playing.</summary>
public sealed record ShowDetails(ProjectionProgram Show, ShowRevision Draft, ShowRevision? Published)
{
    /// <summary>The draft was saved after the last publish (or the show was never published).</summary>
    public bool HasUnpublishedChanges => Published is null || Draft.UpdatedUtc > Published.PublishedUtc;
}

/// <summary>A row in the Show Studio's list.</summary>
public sealed record ShowSummary(Guid Id, string Name, string Description, int SceneCount, DateTime? PublishedUtc, bool HasUnpublishedChanges);

public interface IShowService
{
    /// <summary>Every show, by name, with what the list shows about each.</summary>
    Task<Result<List<ShowSummary>>> GetShowSummariesAsync();

    /// <summary>The show's draft and published revisions, converting it from its old steps first if it has never been.</summary>
    Task<Result<ShowDetails>> GetShowAsync(Guid showId);

    Task<Result<ProjectionProgram>> CreateShowAsync(string name, string? description);

    Task<Result<bool>> RenameShowAsync(Guid showId, string name, string? description);

    /// <summary>Copies the show's draft into a new show (unpublished), named <paramref name="name"/>.</summary>
    Task<Result<ProjectionProgram>> DuplicateShowAsync(Guid showId, string name);

    /// <summary>Saves the draft's scenes. Screens keep playing the published revision until <see cref="PublishAsync"/>.</summary>
    Task<Result<ShowRevision>> SaveDraftAsync(Guid showId, IReadOnlyList<ShowScene> scenes);

    /// <summary>Makes the draft what screens play. Returns the new published revision.</summary>
    Task<Result<ShowRevision>> PublishAsync(Guid showId, string? publishedByUserId);

    /// <summary>Throws the draft's changes away: the draft becomes a copy of the published revision again.</summary>
    Task<Result<ShowRevision>> DiscardDraftAsync(Guid showId);
}

/// <summary>
/// Shows: editing a draft and publishing it. A show is a ProjectionProgram row (see ShowModels.cs);
/// the old step editor's <see cref="IProjectionProgramService"/> still owns deleting and triggering.
/// </summary>
public sealed class ShowService(
    IDbContextFactory<ApplicationDbContext> factory,
    IShowConversionService conversion,
    ShowLocks locks,
    IShowPublishEvents publishEvents,
    ILogger<ShowService> logger) : IShowService
{
    private const string ChangedElsewhere = "Someone else changed this show at the same moment. Reload it and try again.";

    public async Task<Result<List<ShowSummary>>> GetShowSummariesAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            var rows = await ctx.ProjectionPrograms
                .AsNoTracking()
                .TagWith("Active shows with their draft and published revision summary, for the shows list")
                .TagWithCallSite()
                .Where(p => p.IsActive)
                .OrderBy(p => p.Name)
                .Select(p => new
                {
                    p.Id,
                    p.Name,
                    p.Description,
                    Draft = p.Revisions
                        .Where(r => r.IsActive && r.State == ShowRevisionState.Draft)
                        .Select(r => new { r.UpdatedUtc, Scenes = r.Scenes.Count(s => s.IsActive) })
                        .FirstOrDefault(),
                    PublishedUtc = p.Revisions
                        .Where(r => r.IsActive && r.State == ShowRevisionState.Published)
                        .Select(r => r.PublishedUtc)
                        .FirstOrDefault(),
                })
                .ToListAsync();

            return Result<List<ShowSummary>>.Ok([.. rows.Select(r => new ShowSummary(
                r.Id,
                r.Name,
                r.Description,
                r.Draft?.Scenes ?? 0,
                r.PublishedUtc,
                r.PublishedUtc is null || (r.Draft is not null && r.Draft.UpdatedUtc > r.PublishedUtc)))]);
        }
        catch (Exception ex)
        {
            return Result<List<ShowSummary>>.Fail($"Couldn't load the shows: {ex.Message}");
        }
    }

    public async Task<Result<ShowDetails>> GetShowAsync(Guid showId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            ProjectionProgram? show = await ctx.ProjectionPrograms
                .AsNoTracking()
                .TagWith("One active show, for its details page")
                .TagWithCallSite()
                .FirstOrDefaultAsync(p => p.Id == showId && p.IsActive);

            if (show is null)
            {
                return Result<ShowDetails>.Fail("That show doesn't exist.");
            }

            List<ShowRevision> revisions = await LoadLiveRevisionsAsync(ctx, showId);

            if (revisions.All(r => r.State != ShowRevisionState.Draft))
            {
                Result<bool> converted = await conversion.EnsureConvertedAsync(showId);

                if (!converted.IsSuccess)
                {
                    return Result<ShowDetails>.Fail(converted.Error!);
                }

                revisions = await LoadLiveRevisionsAsync(ctx, showId);
            }

            ShowRevision? draft = revisions.FirstOrDefault(r => r.State == ShowRevisionState.Draft);

            // A show with only a published revision (its draft was lost somehow) gets a fresh draft
            // copied from what screens play, rather than being uneditable.
            if (draft is null && revisions.FirstOrDefault(r => r.State == ShowRevisionState.Published) is ShowRevision published)
            {
                await CreateDraftFromAsync(showId, published);
                revisions = await LoadLiveRevisionsAsync(ctx, showId);
                draft = revisions.FirstOrDefault(r => r.State == ShowRevisionState.Draft);
            }

            if (draft is null)
            {
                return Result<ShowDetails>.Fail("That show has nothing to edit yet.");
            }

            return Result<ShowDetails>.Ok(new ShowDetails(show, draft, revisions.FirstOrDefault(r => r.State == ShowRevisionState.Published)));
        }
        catch (Exception ex)
        {
            return Result<ShowDetails>.Fail($"Couldn't load the show: {ex.Message}");
        }
    }

    public async Task<Result<ProjectionProgram>> CreateShowAsync(string name, string? description)
    {
        try
        {
            string? nameError = CheckName(name);

            if (nameError is not null)
            {
                return Result<ProjectionProgram>.Fail(nameError);
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            DateTime now = DateTime.UtcNow;

            ProjectionProgram show = new()
            {
                Id = Guid.NewGuid(),
                Name = name.Trim(),
                Description = description?.Trim() ?? string.Empty,
                IsActive = true,
            };

            show.Revisions.Add(new ShowRevision
            {
                Id = Guid.NewGuid(),
                ProjectionProgramId = show.Id,
                State = ShowRevisionState.Draft,
                RevisionNumber = 0,
                CreatedUtc = now,
                UpdatedUtc = now,
            });

            ctx.ProjectionPrograms.Add(show);
            await ctx.SaveChangesAsync();

            logger.LogInformation("Created show {ShowId} ({Name})", show.Id, show.Name);

            show.Revisions = [];
            return Result<ProjectionProgram>.Ok(show);
        }
        catch (Exception ex)
        {
            return Result<ProjectionProgram>.Fail($"Couldn't create the show: {ex.Message}");
        }
    }

    public async Task<Result<bool>> RenameShowAsync(Guid showId, string name, string? description)
    {
        try
        {
            string? nameError = CheckName(name);

            if (nameError is not null)
            {
                return Result<bool>.Fail(nameError);
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            ProjectionProgram? show = await ctx.ProjectionPrograms.TagWith("The show to rename or re-describe").TagWithCallSite().FirstOrDefaultAsync(p => p.Id == showId && p.IsActive);

            if (show is null)
            {
                return Result<bool>.Fail("That show doesn't exist.");
            }

            show.Name = name.Trim();
            show.Description = description?.Trim() ?? string.Empty;
            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Couldn't rename the show: {ex.Message}");
        }
    }

    public async Task<Result<ProjectionProgram>> DuplicateShowAsync(Guid showId, string name)
    {
        try
        {
            Result<ShowDetails> source = await GetShowAsync(showId);

            if (!source.IsSuccess)
            {
                return Result<ProjectionProgram>.Fail(source.Error!);
            }

            string? nameError = CheckName(name);

            if (nameError is not null)
            {
                return Result<ProjectionProgram>.Fail(nameError);
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            DateTime now = DateTime.UtcNow;

            ProjectionProgram copy = new()
            {
                Id = Guid.NewGuid(),
                Name = name.Trim(),
                Description = source.Data!.Show.Description,
                IsActive = true,
            };

            copy.Revisions.Add(new ShowRevision
            {
                Id = Guid.NewGuid(),
                ProjectionProgramId = copy.Id,
                State = ShowRevisionState.Draft,
                RevisionNumber = 0,
                CreatedUtc = now,
                UpdatedUtc = now,
                Scenes = CloneScenes(source.Data.Draft.Scenes),
            });

            ctx.ProjectionPrograms.Add(copy);
            await ctx.SaveChangesAsync();

            logger.LogInformation("Duplicated show {ShowId} as {CopyId}", showId, copy.Id);

            copy.Revisions = [];
            return Result<ProjectionProgram>.Ok(copy);
        }
        catch (Exception ex)
        {
            return Result<ProjectionProgram>.Fail($"Couldn't duplicate the show: {ex.Message}");
        }
    }

    public async Task<Result<ShowRevision>> SaveDraftAsync(Guid showId, IReadOnlyList<ShowScene> scenes)
    {
        try
        {
            Result<bool> valid = ShowValidator.Validate(scenes);

            if (!valid.IsSuccess)
            {
                return Result<ShowRevision>.Fail(valid.Error!);
            }

            using IDisposable held = await locks.AcquireAsync(showId);
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            ProjectionProgram? show = await ctx.ProjectionPrograms
                .AsNoTracking()
                .TagWith("The active show whose draft is being saved")
                .TagWithCallSite()
                .FirstOrDefaultAsync(p => p.Id == showId && p.IsActive);

            if (show is null)
            {
                return Result<ShowRevision>.Fail("That show doesn't exist.");
            }

            string? referenceError = await CheckReferencesAsync(ctx, show.CompanyId, scenes);

            if (referenceError is not null)
            {
                return Result<ShowRevision>.Fail(referenceError);
            }

            ShowRevision? draft = await ctx.ShowRevisions
                .TagWith("The show's draft revision with its scenes and layers, to save edits to it")
                .TagWithCallSite()
                .Include(r => r.Scenes)
                    .ThenInclude(s => s.Layers)
                .FirstOrDefaultAsync(r => r.ProjectionProgramId == showId && r.IsActive && r.State == ShowRevisionState.Draft);

            if (draft is null)
            {
                return Result<ShowRevision>.Fail("That show has nothing to edit yet. Reload the page.");
            }

            ApplyScenes(ctx, draft, scenes);
            draft.UpdatedUtc = DateTime.UtcNow;

            await ctx.SaveChangesAsync();

            return Result<ShowRevision>.Ok(Trimmed(draft));
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Saving show {ShowId} clashed with another change", showId);
            return Result<ShowRevision>.Fail(ChangedElsewhere);
        }
        catch (Exception ex)
        {
            return Result<ShowRevision>.Fail($"Couldn't save the show: {ex.Message}");
        }
    }

    public async Task<Result<ShowRevision>> PublishAsync(Guid showId, string? publishedByUserId)
    {
        try
        {
            using IDisposable held = await locks.AcquireAsync(showId);
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            ProjectionProgram? show = await ctx.ProjectionPrograms
                .AsNoTracking()
                .TagWith("The active show to publish")
                .TagWithCallSite()
                .FirstOrDefaultAsync(p => p.Id == showId && p.IsActive);

            if (show is null)
            {
                return Result<ShowRevision>.Fail("That show doesn't exist.");
            }

            List<ShowRevision> revisions = await ctx.ShowRevisions
                .TagWith("The show's live revisions with active scenes and layers, to publish the draft")
                .TagWithCallSite()
                .Include(r => r.Scenes.Where(s => s.IsActive))
                    .ThenInclude(s => s.Layers.Where(l => l.IsActive))
                .Where(r => r.ProjectionProgramId == showId && r.IsActive)
                .ToListAsync();

            ShowRevision? draft = revisions.FirstOrDefault(r => r.State == ShowRevisionState.Draft);

            if (draft is null)
            {
                return Result<ShowRevision>.Fail("That show has nothing to publish.");
            }

            if (draft.Scenes.Count == 0)
            {
                return Result<ShowRevision>.Fail("Add a scene before publishing: a show with no scenes would leave screens blank.");
            }

            Result<bool> valid = ShowValidator.Validate(draft.Scenes);

            if (!valid.IsSuccess)
            {
                return Result<ShowRevision>.Fail(valid.Error!);
            }

            // Again here: a file or dashboard may have gone since the draft was saved, and a
            // converted draft was never saved through the checks at all.
            string? referenceError = await CheckReferencesAsync(ctx, show.CompanyId, draft.Scenes);

            if (referenceError is not null)
            {
                return Result<ShowRevision>.Fail(referenceError);
            }

            DateTime now = DateTime.UtcNow;
            int number = revisions.Count == 0 ? 1 : revisions.Max(r => r.RevisionNumber) + 1;

            // Two saves in one transaction: Postgres checks the one-live-published-revision index
            // per statement, so the old one is superseded before the new one is written, and a
            // failure part-way never leaves the show with nothing published.
            await using IDbContextTransaction? transaction = await ShowDb.BeginTransactionIfSupportedAsync(ctx);

            foreach (ShowRevision old in revisions.Where(r => r.State == ShowRevisionState.Published))
            {
                old.State = ShowRevisionState.Superseded;
            }

            await ctx.SaveChangesAsync();

            ShowRevision published = new()
            {
                Id = Guid.NewGuid(),
                ProjectionProgramId = showId,
                State = ShowRevisionState.Published,
                RevisionNumber = number,
                CreatedUtc = now,
                UpdatedUtc = now,
                PublishedUtc = now,
                PublishedByUserId = publishedByUserId,
                Scenes = CloneScenes(draft.Scenes),
            };

            ctx.ShowRevisions.Add(published);
            draft.RevisionNumber = number;
            draft.UpdatedUtc = now;

            await ctx.SaveChangesAsync();

            if (transaction is not null)
            {
                await transaction.CommitAsync();
            }

            logger.LogInformation("Published show {ShowId} revision {RevisionNumber} ({SceneCount} scenes)", showId, number, published.Scenes.Count);

            // Screens playing the show switch to it at their next scene.
            publishEvents.RaisePublished(showId);

            return Result<ShowRevision>.Ok(Trimmed(published));
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Publishing show {ShowId} clashed with another change", showId);
            return Result<ShowRevision>.Fail(ChangedElsewhere);
        }
        catch (Exception ex)
        {
            return Result<ShowRevision>.Fail($"Couldn't publish the show: {ex.Message}");
        }
    }

    public async Task<Result<ShowRevision>> DiscardDraftAsync(Guid showId)
    {
        try
        {
            using IDisposable held = await locks.AcquireAsync(showId);
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<ShowRevision> revisions = await ctx.ShowRevisions
                .TagWith("The show's draft and published revisions with scenes and layers, to discard the draft")
                .TagWithCallSite()
                .Include(r => r.Scenes)
                    .ThenInclude(s => s.Layers)
                .Where(r => r.ProjectionProgramId == showId && r.IsActive && r.State != ShowRevisionState.Superseded)
                .ToListAsync();

            ShowRevision? draft = revisions.FirstOrDefault(r => r.State == ShowRevisionState.Draft);
            ShowRevision? published = revisions.FirstOrDefault(r => r.State == ShowRevisionState.Published);

            if (draft is null || published is null)
            {
                return Result<ShowRevision>.Fail("This show has never been published, so there's nothing to go back to.");
            }

            foreach (ShowScene scene in draft.Scenes)
            {
                scene.IsActive = false;
            }

            foreach (ShowScene scene in CloneScenes(published.Scenes.Where(s => s.IsActive)))
            {
                scene.ShowRevisionId = draft.Id;
                ctx.ShowScenes.Add(scene);
            }

            // Not newer than the published revision, so it reads as "no unpublished changes".
            // Screens keep playing the published revision, so there's nothing to tell them.
            draft.UpdatedUtc = published.PublishedUtc ?? published.CreatedUtc;

            await ctx.SaveChangesAsync();

            return Result<ShowRevision>.Ok(Trimmed(draft));
        }
        catch (Exception ex)
        {
            return Result<ShowRevision>.Fail($"Couldn't discard the changes: {ex.Message}");
        }
    }

    private async Task CreateDraftFromAsync(Guid showId, ShowRevision published)
    {
        using IDisposable held = await locks.AcquireAsync(showId);
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

        if (await ctx.ShowRevisions.AsNoTracking().TagWith("Whether the show already has a draft revision").TagWithCallSite().AnyAsync(r => r.ProjectionProgramId == showId && r.IsActive && r.State == ShowRevisionState.Draft))
        {
            return;
        }

        DateTime stamp = published.PublishedUtc ?? published.CreatedUtc;

        ctx.ShowRevisions.Add(new ShowRevision
        {
            Id = Guid.NewGuid(),
            ProjectionProgramId = showId,
            State = ShowRevisionState.Draft,
            RevisionNumber = published.RevisionNumber,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = stamp,
            Scenes = CloneScenes(published.Scenes),
        });

        await ctx.SaveChangesAsync();
        logger.LogInformation("Show {ShowId} had no draft: made one from published revision {RevisionNumber}", showId, published.RevisionNumber);
    }

    private static async Task<List<ShowRevision>> LoadLiveRevisionsAsync(ApplicationDbContext ctx, Guid showId) =>
        await ctx.ShowRevisions
            .AsNoTracking()
            .TagWith("Live revisions of a show with their active scenes and layers in order")
            .TagWithCallSite()
            .Include(r => r.Scenes.Where(s => s.IsActive).OrderBy(s => s.SortOrder))
                .ThenInclude(s => s.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot))
            .Where(r => r.ProjectionProgramId == showId && r.IsActive && r.State != ShowRevisionState.Superseded)
            .AsSplitQuery()
            .ToListAsync();

    /// <summary>
    /// Updates the draft's scenes and layers in place by id: changed rows are updated, missing ones
    /// switched off, and new ones added under the id the editor gave them (so its next save finds
    /// them). A row the editor brings back (undo) is switched back on.
    /// </summary>
    private static void ApplyScenes(ApplicationDbContext ctx, ShowRevision draft, IReadOnlyList<ShowScene> incoming)
    {
        Dictionary<Guid, ShowScene> existing = draft.Scenes.ToDictionary(s => s.Id);
        HashSet<Guid> kept = [];
        List<ShowScene> ordered = incoming.Where(s => s.IsActive).OrderBy(s => s.SortOrder).ToList();

        for (int i = 0; i < ordered.Count; i++)
        {
            ShowScene source = ordered[i];

            if (source.Id != Guid.Empty && existing.TryGetValue(source.Id, out ShowScene? target))
            {
                kept.Add(target.Id);
                CopySceneFields(source, target);
                target.SortOrder = i;
                target.IsActive = true;
                ApplyLayers(ctx, target, source.Layers);
                continue;
            }

            ShowScene added = CloneScene(source, keepIds: true);
            added.SortOrder = i;
            added.ShowRevisionId = draft.Id;
            kept.Add(added.Id);
            ctx.ShowScenes.Add(added);
        }

        foreach (ShowScene removed in existing.Values.Where(s => s.IsActive && !kept.Contains(s.Id)))
        {
            removed.IsActive = false;
        }
    }

    private static void ApplyLayers(ApplicationDbContext ctx, ShowScene target, IEnumerable<ShowSceneLayer> incoming)
    {
        Dictionary<Guid, ShowSceneLayer> existing = target.Layers.ToDictionary(l => l.Id);
        HashSet<Guid> kept = [];

        foreach (ShowSceneLayer source in incoming.Where(l => l.IsActive))
        {
            if (source.Id != Guid.Empty && existing.TryGetValue(source.Id, out ShowSceneLayer? layer))
            {
                kept.Add(layer.Id);
                layer.Slot = source.Slot;
                layer.Kind = source.Kind;
                layer.SettingsJson = source.SettingsJson;
                layer.IsActive = true;
                continue;
            }

            ShowSceneLayer added = new()
            {
                Id = source.Id != Guid.Empty ? source.Id : Guid.NewGuid(),
                ShowSceneId = target.Id,
                Slot = source.Slot,
                Kind = source.Kind,
                SettingsJson = source.SettingsJson,
            };

            kept.Add(added.Id);
            ctx.ShowSceneLayers.Add(added);
        }

        foreach (ShowSceneLayer removed in existing.Values.Where(l => l.IsActive && !kept.Contains(l.Id)))
        {
            removed.IsActive = false;
        }
    }

    private static void CopySceneFields(ShowScene source, ShowScene target)
    {
        target.Name = string.IsNullOrWhiteSpace(source.Name) ? null : source.Name.Trim();
        target.Layout = source.Layout;
        target.BackgroundKind = source.BackgroundKind;
        target.BackgroundColour = source.BackgroundColour;
        target.BackgroundFileId = source.BackgroundKind is SceneBackgroundKind.Image or SceneBackgroundKind.Video ? source.BackgroundFileId : null;
        target.BackgroundVolume = source.BackgroundVolume;
        target.BackgroundLoop = source.BackgroundLoop;
        target.ContinuePreviousBackground = source.BackgroundKind == SceneBackgroundKind.Video && source.ContinuePreviousBackground;
        target.Transition = source.Transition;
        target.TransitionMilliseconds = source.TransitionMilliseconds;
        target.AdvanceKind = source.AdvanceKind;
        target.DurationMilliseconds = source.DurationMilliseconds;
        target.AdvanceSettingsJson = source.AdvanceKind == SceneAdvanceKind.GameEvent ? source.AdvanceSettingsJson : null;
        target.ConditionsJson = string.IsNullOrWhiteSpace(source.ConditionsJson) ? null : source.ConditionsJson;
        target.CuesJson = string.IsNullOrWhiteSpace(source.CuesJson) ? null : source.CuesJson;
    }

    /// <summary>Copies of the scenes and their layers with new ids, ready to add to another revision.</summary>
    public static List<ShowScene> CloneScenes(IEnumerable<ShowScene> scenes) =>
        scenes.Where(s => s.IsActive).OrderBy(s => s.SortOrder).Select(CloneScene).ToList();

    private static ShowScene CloneScene(ShowScene source) => CloneScene(source, keepIds: false);

    /// <param name="keepIds">Keep the source's ids (a new scene from the editor) rather than making new ones (a copy).</param>
    private static ShowScene CloneScene(ShowScene source, bool keepIds)
    {
        ShowScene copy = new()
        {
            Id = keepIds && source.Id != Guid.Empty ? source.Id : Guid.NewGuid(),
            SortOrder = source.SortOrder,
            IsActive = true,
        };

        CopySceneFields(source, copy);
        copy.Layers = source.Layers
            .Where(l => l.IsActive)
            .Select(l => new ShowSceneLayer
            {
                Id = keepIds && l.Id != Guid.Empty ? l.Id : Guid.NewGuid(),
                ShowSceneId = copy.Id,
                Slot = l.Slot,
                Kind = l.Kind,
                SettingsJson = l.SettingsJson,
            })
            .ToList();
        return copy;
    }

    /// <summary>Everything a scene points at (files, dashboards, kiosks, and what its cues run) must be the show's company's own.</summary>
    public static async Task<string?> CheckReferencesAsync(ApplicationDbContext ctx, int companyId, IEnumerable<ShowScene> scenes)
    {
        ShowValidator.ShowReferences refs = ShowValidator.ReferencedIds(scenes);

        if (refs.FileIds.Count > 0)
        {
            int found = await ctx.FileMetadata.AsNoTracking().TagWith("How many of the referenced files exist in the company, to validate a show").TagWithCallSite()
                .CountAsync(f => refs.FileIds.Contains(f.Id) && f.CompanyId == companyId && f.IsActive);

            if (found != refs.FileIds.Count)
            {
                return "A picture or video in this show isn't in your files any more. Choose it again.";
            }
        }

        if (refs.DashboardIds.Count > 0)
        {
            int found = await ctx.Dashboards.AsNoTracking().TagWith("How many of the referenced dashboards exist in the company, to validate a show").TagWithCallSite()
                .CountAsync(d => refs.DashboardIds.Contains(d.Id) && d.CompanyId == companyId && d.IsActive);

            if (found != refs.DashboardIds.Count)
            {
                return "A dashboard in this show doesn't exist any more. Choose another.";
            }
        }

        if (refs.LaserKioskIds.Count > 0)
        {
            int found = await ctx.Clients.AsNoTracking().TagWith("How many of the referenced laser kiosks exist in the company, to validate a show").TagWithCallSite()
                .CountAsync(c => refs.LaserKioskIds.Contains(c.Id) && c.CompanyId == companyId);

            if (found != refs.LaserKioskIds.Count)
            {
                return "A laser kiosk a scene waits for isn't available. Choose another.";
            }
        }

        return await CheckCueReferencesAsync(ctx, companyId, refs.Cues);
    }

    // Something deleted since the cue was made is let through: the editor points it out and the cue
    // does nothing, but it mustn't stop the rest of the show being saved or published.
    private static async Task<string?> CheckCueReferencesAsync(ApplicationDbContext ctx, int companyId, List<SceneCue> cues)
    {
        HashSet<Guid> kioskIds = [.. cues.Select(c => c.KioskId).OfType<Guid>()];

        if (kioskIds.Count > 0)
        {
            int found = await ctx.Clients.AsNoTracking().TagWith("How many of the kiosks scene cues use exist in the company, to validate a show").TagWithCallSite()
                .CountAsync(c => kioskIds.Contains(c.Id) && c.CompanyId == companyId);

            if (found != kioskIds.Count)
            {
                return "A kiosk a cue uses isn't available. Choose another.";
            }
        }

        HashSet<Guid> dmxSceneIds = ItemsOf(SceneCueKind.Lights);

        if (dmxSceneIds.Count > 0)
        {
            Dictionary<Guid, Guid> kioskByScene = await ctx.DmxScenes.AsNoTracking().TagWith("The kiosk of each DMX scene that scene cues run, to validate a show").TagWithCallSite()
                .Where(s => dmxSceneIds.Contains(s.Id) && s.CompanyId == companyId)
                .ToDictionaryAsync(s => s.Id, s => s.ClientId);

            if (kioskByScene.Count != dmxSceneIds.Count)
            {
                return "A DMX scene a cue runs isn't available. Choose another.";
            }

            if (cues.Any(c => c.Kind == SceneCueKind.Lights && c.ItemId is Guid scene && kioskByScene[scene] != c.KioskId))
            {
                return "A lights cue's DMX scene belongs to another kiosk. Choose one of its own.";
            }
        }

        HashSet<Guid> clipIds = ItemsOf(SceneCueKind.Clip);

        if (clipIds.Count > 0)
        {
            int found = await ctx.AudioClips.AsNoTracking().TagWith("How many of the audio clips scene cues play exist in the company, to validate a show").TagWithCallSite()
                .CountAsync(c => clipIds.Contains(c.Id) && c.CompanyId == companyId);

            if (found != clipIds.Count)
            {
                return "An audio clip a cue plays isn't available. Choose another.";
            }
        }

        HashSet<Guid> playlistIds = ItemsOf(SceneCueKind.Music);

        if (playlistIds.Count > 0)
        {
            int found = await ctx.Playlists.AsNoTracking().TagWith("How many of the playlists scene cues play exist in the company, to validate a show").TagWithCallSite()
                .CountAsync(p => playlistIds.Contains(p.Id) && p.CompanyId == companyId);

            if (found != playlistIds.Count)
            {
                return "A playlist a cue plays isn't available. Choose another.";
            }
        }

        return null;

        HashSet<Guid> ItemsOf(SceneCueKind kind) => [.. cues.Where(c => c.Kind == kind).Select(c => c.ItemId).OfType<Guid>()];
    }

    private static string? CheckName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Give the show a name.";
        }

        return name.Trim().Length > 100 ? "The name can be at most 100 characters." : null;
    }

    /// <summary>Only active scenes and layers, in order, without the tracked graph's back-references.</summary>
    private static ShowRevision Trimmed(ShowRevision revision)
    {
        revision.ProjectionProgram = null;
        revision.Scenes = revision.Scenes.Where(s => s.IsActive).OrderBy(s => s.SortOrder).ToList();

        foreach (ShowScene scene in revision.Scenes)
        {
            scene.ShowRevision = null;
            scene.Layers = scene.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot).ToList();

            foreach (ShowSceneLayer layer in scene.Layers)
            {
                layer.ShowScene = null;
            }
        }

        return revision;
    }
}
