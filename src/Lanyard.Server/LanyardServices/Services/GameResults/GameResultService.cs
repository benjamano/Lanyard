using Lanyard.Application.Services.LaserGames;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

public class GameResultService(
    IDbContextFactory<ApplicationDbContext> factory,
    ILogger<GameResultService> logger) : IGameResultService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly ILogger<GameResultService> _logger = logger;

    public async Task<Result<Guid?>> RecordCompletedGameAsync(Guid clientId, LaserGameStatusDTO status, DateTime? startedAtUtc = null)
    {
        try
        {
            if (status.PlayerScores.Count == 0)
            {
                // A false start or timing glitch can end a game immediately with nobody in it.
                // Recording those would fill the leaderboard with empty games.
                _logger.LogInformation("Skipped recording a completed game for client {ClientId} - no player scores", clientId);

                return Result<Guid?>.Ok(null);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // Kiosk hub calls run as the system tenant, which would otherwise stamp every game as
            // Play2Day. The game belongs to whichever company owns the kiosk that played it.
            int? companyId = await ctx.Clients
                .AsNoTracking()
                .TagWith("Company that owns the kiosk which played a game, to record the result under it")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .Select(x => (int?)x.CompanyId)
                .FirstOrDefaultAsync();

            if (companyId is null)
            {
                _logger.LogWarning("Dropped a completed game for client {ClientId} - client not found", clientId);

                return Result<Guid?>.Fail("Cannot record the completed game: the client was not found.");
            }

            DateTime playedAtUtc = DateTime.UtcNow;

            // A start outside this game's possible window belongs to some other game (or a clock
            // glitch): after the end, or longer before it than the game could have lasted. Drop
            // it and let readers estimate instead.
            DateTime earliestPossibleStartUtc = playedAtUtc.AddSeconds(-(status.TotalTimeSeconds + StartTimeSlackSeconds));
            DateTime? plausibleStartUtc = startedAtUtc is { } start && start <= playedAtUtc && start >= earliestPossibleStartUtc
                ? start
                : null;

            int? shareLocationId = await LaserGameShareService.FindSharingLocationAsync(ctx, clientId);

            GameResult gameResult = new()
            {
                Id = Guid.NewGuid(),
                CompanyId = companyId.Value,
                ClientId = clientId,
                PlayedAtUtc = playedAtUtc,
                StartedAtUtc = plausibleStartUtc,
                DurationSeconds = status.TotalTimeSeconds,
                GameMode = status.ModeOfScores(),
                ShareToken = shareLocationId is null ? null : LaserGameShareService.NewToken(),
                ShareLocationId = shareLocationId,
                PlayerScores = [.. status.PlayerScores.Select(x => new GameResultPlayerScore
                {
                    Id = Guid.NewGuid(),
                    GunId = x.GunId,
                    PlayerName = null,
                    Score = x.Score,
                    Accuracy = x.Accuracy,
                    Team = x.Team
                })]
            };

            ctx.GameResults.Add(gameResult);

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Recorded completed game {GameResultId} for client {ClientId} in company {CompanyId} with {PlayerCount} player(s)", gameResult.Id, clientId, gameResult.CompanyId, gameResult.PlayerScores.Count);

            return Result<Guid?>.Ok(gameResult.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record completed game for client {ClientId}", clientId);

            return Result<Guid?>.Fail($"Failed to record the completed game: {ex.Message}");
        }
    }

    // How long after a game ends its scores can still be corrected. Covers the whole ending on the
    // Arena screen (ArenaScreenDirector), which goes on taking scores until it leaves the game.
    private static readonly TimeSpan LateScoreWindow = TimeSpan.FromSeconds(30);

    public async Task<Result<bool>> UpdateLateScoresAsync(Guid gameResultId, LaserGameStatusDTO status)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            DateTime endedSinceUtc = DateTime.UtcNow - LateScoreWindow;

            GameResult? game = await ctx.GameResults
                .TagWith("The game a kiosk has just finished, to correct with scores that arrived late")
                .TagWithCallSite()
                .Include(x => x.PlayerScores)
                .FirstOrDefaultAsync(x => x.Id == gameResultId && x.PlayedAtUtc >= endedSinceUtc);

            if (game is null)
            {
                return Result<bool>.Ok(false);
            }

            foreach (PlayerScoreDTO late in status.PlayerScores.Where(x => x.Score != 0))
            {
                GameResultPlayerScore? saved = game.PlayerScores.FirstOrDefault(x => x.GunId == late.GunId);

                if (saved is null)
                {
                    // Added to the set, not the list: with its id already filled in, EF would take
                    // one found on a tracked game for a row that exists.
                    ctx.GameResultPlayerScores.Add(new GameResultPlayerScore
                    {
                        Id = Guid.NewGuid(),
                        GameResultId = game.Id,
                        GunId = late.GunId,
                        Score = late.Score,
                        Accuracy = late.Accuracy,
                        Team = late.Team
                    });

                    continue;
                }

                saved.Score = late.Score;
                saved.Accuracy = late.Accuracy;
                saved.Team = late.Team;
            }

            int changed = await ctx.SaveChangesAsync();

            if (changed > 0)
            {
                _logger.LogInformation("Corrected {ScoreCount} score(s) that arrived after game {GameResultId} ended", changed, game.Id);
            }

            return Result<bool>.Ok(changed > 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save late scores for game {GameResultId}", gameResultId);

            return Result<bool>.Fail($"Failed to save the late scores: {ex.Message}");
        }
    }

    // Leeway on top of the game's configured length when judging whether a start is plausible:
    // status reports are batched, so the edges can land a little late.
    private const int StartTimeSlackSeconds = 120;

    // Solo modes as a list EF can translate, for leaving solo games out of team totals.
    private static readonly GameMode[] SoloModes = [.. Enum.GetValues<GameMode>().Where(x => x.IsSolo())];

    public async Task<Result<IReadOnlyList<RecentGameDTO>>> GetRecentGamesAsync(Guid clientId, int take, int? companyId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IQueryable<GameResult> query = ctx.GameResults
                .AsNoTracking()
                .TagWith("Past games on a kiosk with player scores, for the Recent games widget")
                .TagWithCallSite()
                .Include(x => x.PlayerScores)
                .Where(x => x.ClientId == clientId);

            // Kiosk displays run as the system tenant, so scope to the dashboard's company here.
            if (companyId.HasValue)
            {
                query = query.Where(x => x.CompanyId == companyId.Value);
            }

            List<GameResult> games = await query
                .OrderByDescending(x => x.PlayedAtUtc)
                .Take(Math.Max(1, take))
                .ToListAsync();

            List<RecentGameDTO> recentGames = [.. games.Select(ToRecentGame)];
            GunNameLookup names = await GunNameLookup.LoadAsync(ctx, [clientId]);

            foreach (RecentGameDTO game in recentGames)
            {
                game.WinningGunName = game.WinningGunId is int gunId ? names.NameOf(clientId, gunId) : null;
            }

            return Result<IReadOnlyList<RecentGameDTO>>.Ok(recentGames);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load recent games for client {ClientId}", clientId);

            return Result<IReadOnlyList<RecentGameDTO>>.Fail($"Failed to load recent games: {ex.Message}");
        }
    }

    // Static and public so the winner rules can be tested without a database.
    public static RecentGameDTO ToRecentGame(GameResult game)
    {
        RecentGameDTO dto = new()
        {
            Id = game.Id,
            EndedAtUtc = game.PlayedAtUtc,
            StartedAtUtc = game.StartedAtUtc ?? game.PlayedAtUtc.AddSeconds(-game.DurationSeconds),
            StartIsEstimate = game.StartedAtUtc is null,
            PlayerCount = game.PlayerScores.Count,
            IsSolo = IsSoloGame(game),
        };

        if (!dto.IsSolo)
        {
            dto.TeamTotals = [.. game.PlayerScores
                .Where(x => x.Team != null)
                .GroupBy(x => x.Team!.Value)
                .Select(g => new RecentGameTeamTotalDTO { Team = g.Key, TotalScore = g.Sum(x => x.Score) })
                .OrderByDescending(x => x.TotalScore)
                .ThenBy(x => x.Team)];
        }

        if (dto.TeamTotals.Count > 0)
        {
            RecentGameTeamTotalDTO top = dto.TeamTotals[0];

            dto.WinningScore = top.TotalScore;
            dto.IsDraw = dto.TeamTotals.Count(x => x.TotalScore == top.TotalScore) > 1;
            dto.WinningTeam = dto.IsDraw ? null : top.Team;
        }
        else if (game.PlayerScores.Count > 0)
        {
            // Solo game, or nobody had a team: the best gun wins.
            int topScore = game.PlayerScores.Max(x => x.Score);
            List<GameResultPlayerScore> topGuns = [.. game.PlayerScores.Where(x => x.Score == topScore)];

            dto.WinningScore = topScore;
            dto.IsDraw = topGuns.Count > 1;
            dto.WinningGunId = dto.IsDraw ? null : topGuns[0].GunId;
        }

        return dto;
    }

    // A solo mode is played every player for themselves, but the box still tags every gun with a
    // team (all the same one), so team totals would always crown that team. A game with fewer than
    // two teams in it is treated the same way whatever its mode, since beating nobody isn't winning
    // (as GameWinner rules); that also covers solo games saved without a mode (older games, older
    // kiosks). Public so the projection "last game winner" text uses the same rule.
    public static bool IsSoloGame(GameMode? mode, IEnumerable<Team?> teams)
    {
        if (mode is GameMode known && known.IsSolo())
        {
            return true;
        }

        return teams.Where(x => x != null).Distinct().Count() < 2;
    }

    private static bool IsSoloGame(GameResult game) => IsSoloGame(game.GameMode, game.PlayerScores.Select(x => x.Team));

    public async Task<Result<IReadOnlyList<HallOfFameEntryDTO>>> GetTopScoresAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId)
    {
        return await GetTopEntriesAsync(period, take, clientId, companyId, orderByAccuracy: false);
    }

    public async Task<Result<IReadOnlyList<HallOfFameEntryDTO>>> GetTopAccuracyAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId)
    {
        return await GetTopEntriesAsync(period, take, clientId, companyId, orderByAccuracy: true);
    }

    public async Task<Result<IReadOnlyList<HallOfFameTeamTotalDTO>>> GetTopTeamTotalsAsync(HallOfFamePeriod period, Guid? clientId, int? companyId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<HallOfFameTeamTotalDTO> totals = await BuildScoreQuery(ctx, period, clientId, companyId)
                .Where(x => x.Team != null)
                // Same rule as IsSoloGame: no solo-mode games, and no games with fewer than two teams.
                .Where(x => x.GameResult!.GameMode == null || !SoloModes.Contains(x.GameResult.GameMode.Value))
                .Where(x => x.GameResult!.PlayerScores.Where(p => p.Team != null).Select(p => p.Team).Distinct().Count() >= 2)
                .GroupBy(x => x.Team!.Value)
                .Select(g => new HallOfFameTeamTotalDTO
                {
                    Team = g.Key,
                    TotalScore = g.Sum(x => x.Score),
                    GameCount = g.Select(x => x.GameResultId).Distinct().Count()
                })
                .OrderByDescending(x => x.TotalScore)
                .ToListAsync();

            return Result<IReadOnlyList<HallOfFameTeamTotalDTO>>.Ok(totals);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load Hall of Fame team totals for period {Period}", period);

            return Result<IReadOnlyList<HallOfFameTeamTotalDTO>>.Fail($"Failed to load team totals: {ex.Message}");
        }
    }

    private async Task<Result<IReadOnlyList<HallOfFameEntryDTO>>> GetTopEntriesAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId, bool orderByAccuracy)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IQueryable<GameResultPlayerScore> query = BuildScoreQuery(ctx, period, clientId, companyId);

            // Ties break on the other metric, then on recency, so the board is stable between
            // refreshes rather than reshuffling equal rows on every poll.
            IOrderedQueryable<GameResultPlayerScore> orderedQuery = orderByAccuracy
                ? query.OrderByDescending(x => x.Accuracy).ThenByDescending(x => x.Score)
                : query.OrderByDescending(x => x.Score).ThenByDescending(x => x.Accuracy);

            var rows = await orderedQuery
                .ThenByDescending(x => x.GameResult!.PlayedAtUtc)
                .Take(take)
                .Select(x => new
                {
                    x.GameResult!.ClientId,
                    Entry = new HallOfFameEntryDTO
                    {
                        GunId = x.GunId,
                        PlayerName = x.PlayerName,
                        Score = x.Score,
                        Accuracy = x.Accuracy,
                        Team = x.Team,
                        PlayedAtUtc = x.GameResult.PlayedAtUtc
                    }
                })
                .ToListAsync();

            // By today's names, so a correction shows on old scores too.
            GunNameLookup names = await GunNameLookup.LoadAsync(ctx, rows.Select(x => x.ClientId));

            foreach (var row in rows)
            {
                row.Entry.PlayerName ??= names.NameOf(row.ClientId, row.Entry.GunId);
            }

            List<HallOfFameEntryDTO> entries = [.. rows.Select(x => x.Entry)];

            return Result<IReadOnlyList<HallOfFameEntryDTO>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load Hall of Fame entries for period {Period}", period);

            return Result<IReadOnlyList<HallOfFameEntryDTO>>.Fail($"Failed to load leaderboard entries: {ex.Message}");
        }
    }

    private static IQueryable<GameResultPlayerScore> BuildScoreQuery(ApplicationDbContext ctx, HallOfFamePeriod period, Guid? clientId, int? companyId)
    {
        DateTime? fromUtc = period.ToUtcLowerBound(DateTime.Now);

        IQueryable<GameResultPlayerScore> query = ctx.GameResultPlayerScores
            .AsNoTracking()
            .TagWith("Hall of Fame player scores with their game, for the chosen period and scope")
            .TagWithCallSite()
            .Include(x => x.GameResult);

        if (fromUtc.HasValue)
        {
            query = query.Where(x => x.GameResult!.PlayedAtUtc >= fromUtc.Value);
        }

        // A null clientId is venue-wide. Clients are not location-scoped (Client has no
        // LocationId), so there is no per-location variant of this.
        if (clientId.HasValue)
        {
            query = query.Where(x => x.GameResult!.ClientId == clientId.Value);
        }

        // The tenant filter already does this for signed-in staff, but kiosk displays run as the
        // system tenant and see every company's games unless the caller scopes them here.
        if (companyId.HasValue)
        {
            query = query.Where(x => x.GameResult!.CompanyId == companyId.Value);
        }

        return query;
    }
}
