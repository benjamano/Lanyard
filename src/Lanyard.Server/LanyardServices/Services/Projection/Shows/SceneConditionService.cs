using System.Collections.Concurrent;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

public interface ISceneConditionService
{
    /// <summary>
    /// Whether a scene with these "show only when…" conditions (WidgetShowConditions JSON) shows
    /// right now for <paramref name="companyId"/>'s screens. No conditions: always. Fails closed:
    /// anything misconfigured (another company's kiosk, a removed location) or unreadable hides it.
    /// </summary>
    Task<bool> IsShownAsync(string? conditionsJson, int companyId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Scene conditions, checked by the runner as it moves from scene to scene: the same conditions,
/// and the same evaluator, as automations and dashboard widgets. What they look up (kiosks,
/// locations' opening hours, the day's parties) is cached for a minute, so a show of short scenes
/// doesn't hit the database at every one.
/// </summary>
public sealed class SceneConditionService(
    ISystemDbContextFactory factory,
    IPartyScheduleProvider parties,
    ILaserGameStatusStore gameStatus,
    ILogger<SceneConditionService> logger) : ISceneConditionService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, (DateTime At, AutomationClientInfo? Info)> _clients = new();
    private readonly ConcurrentDictionary<int, (DateTime At, AutomationLocationInfo? Info)> _locations = new();
    private readonly ConcurrentDictionary<(int CompanyId, int LocationId), (DateTime At, IReadOnlyList<PartySlot>? Parties)> _parties = new();

    /// <summary>The time conditions are checked at. Settable for tests.</summary>
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    public async Task<bool> IsShownAsync(string? conditionsJson, int companyId, CancellationToken cancellationToken = default)
    {
        List<AutomationRuleCondition> conditions = WidgetShowConditions.Parse(conditionsJson);

        if (conditions.Count == 0)
        {
            return true;
        }

        try
        {
            DateTime now = UtcNow();
            Dictionary<Guid, AutomationClientInfo?> clients = [];
            Dictionary<int, AutomationLocationInfo?> locations = [];
            Dictionary<int, IReadOnlyList<PartySlot>?> partiesAt = [];

            foreach (AutomationRuleCondition condition in conditions)
            {
                switch (condition.ConditionType)
                {
                    case AutomationConditionType.ClientGameStatus
                        when AutomationConditionParameters.TryParse(condition.ParametersJson, out ClientGameStatusConditionParameters? game):
                        clients[game.ClientId] = await ClientAsync(game.ClientId, now, cancellationToken);
                        break;

                    case AutomationConditionType.DuringOpeningHours
                        when AutomationConditionParameters.TryParse(condition.ParametersJson, out OpeningHoursConditionParameters? hours):
                        locations[hours.LocationId] = await LocationAsync(hours.LocationId, now, cancellationToken);
                        break;

                    case AutomationConditionType.PartyInProgress
                        when AutomationConditionParameters.TryParse(condition.ParametersJson, out PartyInProgressConditionParameters? party):
                        locations[party.LocationId] = await LocationAsync(party.LocationId, now, cancellationToken);
                        partiesAt[party.LocationId] = await PartiesAsync(companyId, party.LocationId, now, cancellationToken);
                        break;
                }
            }

            return AutomationConditionEvaluator.Evaluate(
                conditions,
                companyId,
                now,
                id => clients.GetValueOrDefault(id),
                IsInGame,
                id => locations.GetValueOrDefault(id),
                id => partiesAt.GetValueOrDefault(id)).Passed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Couldn't check a scene's conditions; hiding it");
            return false;
        }
    }

    private async Task<AutomationClientInfo?> ClientAsync(Guid id, DateTime now, CancellationToken cancellationToken)
    {
        if (_clients.TryGetValue(id, out var cached) && now - cached.At < CacheFor)
        {
            return cached.Info;
        }

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        AutomationClientInfo? info = await ctx.Clients.AsNoTracking().TagWith("Company and name of a kiosk, for scene conditions (cached briefly)").TagWithCallSite()
            .Where(c => c.Id == id)
            .Select(c => new AutomationClientInfo(c.CompanyId, c.Name))
            .FirstOrDefaultAsync(cancellationToken);

        _clients[id] = (now, info);
        return info;
    }

    private async Task<AutomationLocationInfo?> LocationAsync(int id, DateTime now, CancellationToken cancellationToken)
    {
        if (_locations.TryGetValue(id, out var cached) && now - cached.At < CacheFor)
        {
            return cached.Info;
        }

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        // A deactivated location is left out, so its conditions fail closed.
        var row = await ctx.Locations.AsNoTracking().TagWith("Company, name and opening hours of a location, for scene conditions (cached briefly)").TagWithCallSite()
            .Where(l => l.Id == id && l.IsActive)
            .Select(l => new { l.CompanyId, l.Name, Hours = l.OpeningHours.Where(h => h.IsActive).ToList() })
            .FirstOrDefaultAsync(cancellationToken);

        AutomationLocationInfo? info = row is null ? null : new AutomationLocationInfo(row.CompanyId, row.Name, row.Hours);
        _locations[id] = (now, info);
        return info;
    }

    private async Task<IReadOnlyList<PartySlot>?> PartiesAsync(int companyId, int locationId, DateTime now, CancellationToken cancellationToken)
    {
        if (_parties.TryGetValue((companyId, locationId), out var cached) && now - cached.At < CacheFor)
        {
            return cached.Parties;
        }

        Result<IReadOnlyList<PartySlot>> loaded = await parties.GetDayAsync(companyId, locationId, now, cancellationToken);

        // A failed read isn't cached: the next scene tries again.
        if (!loaded.IsSuccess)
        {
            return null;
        }

        _parties[(companyId, locationId)] = (now, loaded.Data);
        return loaded.Data;
    }

    // The status store, as the automation engine uses: it's cleared when a kiosk disconnects.
    private bool IsInGame(Guid clientId) =>
        gameStatus.TryGetStatus(clientId, out LaserGameStatusDTO? status) && status?.Status == GameStatus.InGame;
}
