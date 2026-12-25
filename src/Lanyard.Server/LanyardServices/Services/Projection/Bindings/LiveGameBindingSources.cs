using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Projection.Bindings;

/// <summary>
/// Shared by the live game sources: the latest status the game kiosk published, from memory
/// (ILaserGameStatusStore), and only while a game is on. The kiosk is checked to be the company's
/// first: the store holds every company's kiosks, and a rule's ids are only text.
/// </summary>
public abstract class LiveGameBindingSource(ILaserGameStatusStore store, ISystemDbContextFactory factory) : IProjectionBindingSource
{
    public abstract string Key { get; }

    protected abstract string? Describe(LaserGameStatusDTO status);

    public async Task<Result<string?>> ResolveAsync(ProjectionBindingContext context, CancellationToken cancellationToken)
    {
        Guid gameClientId = context.GameClientId ?? context.ClientId;

        if (gameClientId == Guid.Empty || !store.TryGetStatus(gameClientId, out LaserGameStatusDTO? status) || status is null || status.Status != GameStatus.InGame)
        {
            return Result<string?>.Ok(null);
        }

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        bool ours = await ctx.Clients
            .AsNoTracking()
            .TagWith("Whether the kiosk running the game belongs to this company")
            .TagWithCallSite()
            .AnyAsync(c => c.Id == gameClientId && c.CompanyId == context.CompanyId, cancellationToken);

        return Result<string?>.Ok(ours ? Describe(status) : null);
    }
}

/// <summary>"2 minutes", "1 minute 30 seconds", "45 seconds": how long is left, said the way a person would.</summary>
public sealed class GameTimeLeftBindingSource(ILaserGameStatusStore store, ISystemDbContextFactory factory) : LiveGameBindingSource(store, factory)
{
    public override string Key => ProjectionBindingKeys.GameTimeLeft;

    protected override string? Describe(LaserGameStatusDTO status) => Say(status.TimeRemainingSeconds);

    public static string? Say(int seconds)
    {
        if (seconds <= 0)
        {
            return null;
        }

        int minutes = seconds / 60;
        int rest = seconds % 60;

        string Minutes() => minutes == 1 ? "1 minute" : $"{minutes} minutes";
        string Seconds() => rest == 1 ? "1 second" : $"{rest} seconds";

        return (minutes, rest) switch
        {
            (0, _) => Seconds(),
            (_, 0) => Minutes(),
            _ => $"{Minutes()} {Seconds()}"
        };
    }
}

/// <summary>"Red team": the team with the most points right now. Nothing on a draw or a solo game.</summary>
public sealed class GameLeadingTeamBindingSource(ILaserGameStatusStore store, ISystemDbContextFactory factory) : LiveGameBindingSource(store, factory)
{
    public override string Key => ProjectionBindingKeys.GameLeadingTeam;

    protected override string? Describe(LaserGameStatusDTO status) => Leader(status.PlayerScores);

    public static string? Leader(IEnumerable<PlayerScoreDTO> scores)
    {
        List<(Team Team, int Total)> totals = scores
            .Where(s => s.Team is not null)
            .GroupBy(s => s.Team!.Value)
            .Select(g => (g.Key, g.Sum(s => s.Score)))
            .OrderByDescending(t => t.Item2)
            .ToList();

        if (totals.Count < 2 || totals[0].Total == totals[1].Total)
        {
            return null;
        }

        return $"{totals[0].Team} team";
    }
}
