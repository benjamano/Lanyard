using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

public interface IShowConversionService
{
    /// <summary>
    /// Builds a Draft and a Published revision from the program's old steps, unless it already has
    /// one. With <paramref name="replace"/> the existing revisions are superseded and rebuilt: the
    /// old step editor uses that so its saves still reach screens until the show editor replaces it.
    /// </summary>
    Task<Result<bool>> EnsureConvertedAsync(Guid programId, bool replace = false, CancellationToken cancellationToken = default);

    /// <summary>Converts every active program that has no revision yet. Returns how many it converted.</summary>
    Task<Result<int>> ConvertAllMissingAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Turns old projection programs into shows (see <see cref="ShowStepConverter"/>). The program row
/// and its id are kept, so every kiosk assignment, automation, button and widget pointing at it
/// keeps working. Safe to run any number of times: a program that has revisions is left alone.
/// Each program is converted under its <see cref="ShowLocks"/> lock, so the startup sweep, an
/// on-demand conversion and an editor publish can't change the same show's revisions at once.
/// </summary>
public sealed class ShowConversionService(ISystemDbContextFactory factory, ShowLocks locks, IShowPublishEvents publishEvents, ILogger<ShowConversionService> logger) : IShowConversionService
{

    public async Task<Result<bool>> EnsureConvertedAsync(Guid programId, bool replace = false, CancellationToken cancellationToken = default)
    {
        try
        {
            using IDisposable held = await locks.AcquireAsync(programId, cancellationToken);
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

            return Result<bool>.Ok(await ConvertAsync(ctx, programId, replace, cancellationToken));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't convert projection program {ProgramId} into a show", programId);
            return Result<bool>.Fail($"Couldn't convert the program into a show: {ex.Message}");
        }
    }

    public async Task<Result<int>> ConvertAllMissingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            List<Guid> programIds;

            await using (ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken))
            {
                programIds = await ctx.ProjectionPrograms
                    .AsNoTracking()
                    .TagWith("Active projection programs with no show revision yet, to convert into shows")
                    .TagWithCallSite()
                    .Where(p => p.IsActive && !p.Revisions.Any(r => r.IsActive))
                    .Select(p => p.Id)
                    .ToListAsync(cancellationToken);
            }

            int converted = 0;

            foreach (Guid programId in programIds)
            {
                // One context per program, so one bad program doesn't stop the rest.
                try
                {
                    using IDisposable held = await locks.AcquireAsync(programId, cancellationToken);
                    await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

                    if (await ConvertAsync(ctx, programId, replace: false, cancellationToken))
                    {
                        converted++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Couldn't convert projection program {ProgramId} into a show", programId);
                }
            }

            if (converted > 0)
            {
                logger.LogInformation("Converted {Count} projection programs into shows", converted);
            }

            return Result<int>.Ok(converted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result<int>.Fail($"Couldn't convert projection programs into shows: {ex.Message}");
        }
    }

    private async Task<bool> ConvertAsync(ApplicationDbContext ctx, Guid programId, bool replace, CancellationToken cancellationToken)
    {
        ProjectionProgram? program = await ctx.ProjectionPrograms
            .TagWith("Projection program with its active revisions, to convert into a show")
            .TagWithCallSite()
            .Include(p => p.Revisions.Where(r => r.IsActive))
            .FirstOrDefaultAsync(p => p.Id == programId && p.IsActive, cancellationToken);

        if (program is null)
        {
            return false;
        }

        List<ShowRevision> current = program.Revisions.Where(r => r.State != ShowRevisionState.Superseded).ToList();

        if (current.Count > 0 && !replace)
        {
            return false;
        }

        List<ProjectionProgramStep> steps = await ctx.ProjectionProgramSteps
            .AsNoTracking()
            .TagWith("Active steps of a projection program with templates and parameters, for show conversion")
            .TagWithCallSite()
            .Include(s => s.Template)
            .Include(s => s.ParameterValues)
                .ThenInclude(v => v.Parameter)
            .Where(s => s.ProjectionProgramId == programId && s.IsActive)
            .ToListAsync(cancellationToken);

        int nextNumber = program.Revisions.Count == 0 ? 1 : program.Revisions.Max(r => r.RevisionNumber) + 1;

        // Superseded first, in its own save, because Postgres checks the one-live-revision index
        // per statement; one transaction so a failure never leaves the show with nothing to play.
        await using IDbContextTransaction? transaction = await ShowDb.BeginTransactionIfSupportedAsync(ctx, cancellationToken);

        foreach (ShowRevision revision in current)
        {
            revision.State = ShowRevisionState.Superseded;

            // A replaced draft was never published: nothing to keep it for.
            if (revision.PublishedUtc is null)
            {
                revision.IsActive = false;
            }
        }

        await ctx.SaveChangesAsync(cancellationToken);

        DateTime now = DateTime.UtcNow;

        ctx.ShowRevisions.Add(new ShowRevision
        {
            Id = Guid.NewGuid(),
            ProjectionProgramId = programId,
            State = ShowRevisionState.Draft,
            RevisionNumber = nextNumber,
            CreatedUtc = now,
            UpdatedUtc = now,
            ConvertedFromSteps = true,
            Scenes = ShowStepConverter.Convert(steps),
        });

        ctx.ShowRevisions.Add(new ShowRevision
        {
            Id = Guid.NewGuid(),
            ProjectionProgramId = programId,
            State = ShowRevisionState.Published,
            RevisionNumber = nextNumber,
            CreatedUtc = now,
            UpdatedUtc = now,
            PublishedUtc = now,
            ConvertedFromSteps = true,
            Scenes = ShowStepConverter.Convert(steps),
        });

        await ctx.SaveChangesAsync(cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        logger.LogInformation("Converted projection program {ProgramId} ({StepCount} steps) into show revision {RevisionNumber}", programId, steps.Count, nextNumber);

        // A rebuild (the step editor saved) is a new publish: screens playing it pick it up.
        if (current.Count > 0)
        {
            publishEvents.RaisePublished(programId);
        }

        return true;
    }
}
