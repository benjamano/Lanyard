using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

public class ActionRunner(
    IEnumerable<IActionExecutor> executors,
    ISystemDbContextFactory contextFactory,
    ILogger<ActionRunner> logger) : IActionRunner
{
    private readonly List<IActionExecutor> _executors = [.. executors];

    public async Task<Result<bool>> RunAsync(ActionRequest request, CancellationToken ct = default)
    {
        try
        {
            IActionExecutor? executor = _executors.FirstOrDefault(e => e.CanHandle(request.ActionType));

            // A type AutomationActionTargets doesn't know can't be checked, so it isn't run.
            if (executor is null || !AutomationActionTargets.IsKnown(request.ActionType))
            {
                return Result<bool>.Fail($"Action type not supported: {request.ActionType}");
            }

            if (!AutomationActionTargets.TryRead(request.ActionType, request.ParametersJson, out AutomationActionTarget target))
            {
                return Result<bool>.Fail("The action's settings couldn't be read.");
            }

            string? refused = await CheckTargetAsync(target, request.CompanyId, ct);

            if (refused is not null)
            {
                logger.LogWarning("Refused {ActionType} from {Source} for company {CompanyId}: {Error}", request.ActionType, request.Source, request.CompanyId, refused);
                return Result<bool>.Fail(refused);
            }

            // Never saved: it only carries the settings, and the company the DMX executor checks.
            OneOffAction action = new()
            {
                Id = Guid.NewGuid(),
                ActionType = request.ActionType,
                ParametersJson = request.ParametersJson,
                IsActive = true,
                ClipSource = request.ClipSource,
                AutomationRule = new AutomationRule { Name = request.Source, CompanyId = request.CompanyId },
            };

            (bool success, string? error) = await executor.ExecuteAsync(action, request.SourceClientId ?? Guid.Empty);

            if (!success)
            {
                logger.LogWarning("{ActionType} from {Source} on client {ClientId} failed: {Error}", request.ActionType, request.Source, target.ClientId, error);
            }

            return success ? Result<bool>.Ok(true) : Result<bool>.Fail(error ?? "The action failed.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ActionType} from {Source} failed", request.ActionType, request.Source);
            return Result<bool>.Fail($"The action failed: {ex.Message}");
        }
    }

    // This context sees every company, so the company is part of every lookup. Something that isn't
    // there, something deleted and something of another company's get the same answer.
    private async Task<string?> CheckTargetAsync(AutomationActionTarget target, int companyId, CancellationToken ct)
    {
        if (target.ClientId == Guid.Empty)
        {
            return "The action has no kiosk chosen.";
        }

        await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync(ct);

        bool ownKiosk = await ctx.Clients
            .AsNoTracking()
            .TagWith("Whether the kiosk an action drives belongs to the company running it")
            .TagWithCallSite()
            .AnyAsync(c => c.Id == target.ClientId && c.CompanyId == companyId, ct);

        if (!ownKiosk)
        {
            return "The action's kiosk isn't available.";
        }

        foreach ((AutomationActionTargetKind kind, Guid id) in target.References)
        {
            bool own = kind switch
            {
                AutomationActionTargetKind.Playlist => await ctx.Playlists.AsNoTracking()
                    .TagWith("Whether the playlist an action plays belongs to the company running it").TagWithCallSite()
                    .AnyAsync(x => x.Id == id && x.CompanyId == companyId && x.DeleteDate == null, ct),
                AutomationActionTargetKind.ProjectionProgram => await ctx.ProjectionPrograms.AsNoTracking()
                    .TagWith("Whether the show an action plays belongs to the company running it").TagWithCallSite()
                    .AnyAsync(x => x.Id == id && x.CompanyId == companyId && x.IsActive, ct),
                AutomationActionTargetKind.DmxScene => await ctx.DmxScenes.AsNoTracking()
                    .TagWith("Whether the DMX scene an action runs belongs to the company running it").TagWithCallSite()
                    .AnyAsync(x => x.Id == id && x.CompanyId == companyId && x.IsActive, ct),
                AutomationActionTargetKind.AudioClip => await ctx.AudioClips.AsNoTracking()
                    .TagWith("Whether the audio clip an action plays belongs to the company running it").TagWithCallSite()
                    .AnyAsync(x => x.Id == id && x.CompanyId == companyId && x.DeleteDate == null, ct),
                _ => false,
            };

            if (!own)
            {
                return $"The action's {AutomationActionTargets.Describe(kind)} isn't available.";
            }
        }

        return null;
    }
}
