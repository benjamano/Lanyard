using Lanyard.Application.Services.Tenancy;
using Lanyard.Application.Services.LaserGames;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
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
    ISystemDbContextFactory systemFactory,
    IHallOfFameCache hallOfFameCache,
    TimeProvider timeProvider,
    ILogger<GameResultService> logger,
    ITenantContext? tenant = null) : IGameResultService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly ISystemDbContextFactory _systemFactory = systemFactory;
    private readonly IHallOfFameCache _hallOfFameCache = hallOfFameCache;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<GameResultService> _logger = logger;
    private readonly ITenantContext? _tenant = tenant;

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

            // After the save, so a widget reloading on Changed is guaranteed to see this game.
            _hallOfFameCache.Invalidate(gameResult.CompanyId);

            _logger.LogInformation("Recorded completed game {GameResultId} for client {ClientId} in company {CompanyId} with {PlayerCount} player(s)", gameResult.Id, clientId, gameResult.CompanyId, gameResult.PlayerScores.Count);

            return Result<Guid?>.Ok(gameResult.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record completed game for client {ClientId}", clientId);

            return Result<Guid?>.Fail($"Failed to record the completed game: {ex.Message}");
        }
    }

    public async Task<Result<HallOfFameSnapshotDTO>> GetHallOfFameAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId)
    {
        Result<HallOfFameBoardsDTO> boards = await GetBoardsAsync(period, clientId, companyId);
        if (boards.Data is null)
        {
            return Result<HallOfFameSnapshotDTO>.Fail(boards.Error ?? "Failed to load the Hall of Fame.");
        }

        Result<IReadOnlyList<HallOfFameTeamTotalDTO>> teamTotals = await GetTopTeamTotalsAsync(period, clientId, companyId);
        if (teamTotals.Data is null)
        {
            return Result<HallOfFameSnapshotDTO>.Fail(teamTotals.Error ?? "Failed to load the Hall of Fame.");
        }

        return Result<HallOfFameSnapshotDTO>.Ok(new HallOfFameSnapshotDTO
        {
            TopScores = [.. boards.Data.TopScores.Take(take)],
            TopAccuracy = [.. boards.Data.TopAccuracy.Take(take)],
            TeamTotals = teamTotals.Data
        });
    }

    private Task<Result<HallOfFameBoardsDTO>> GetBoardsAsync(HallOfFamePeriod period, Guid? clientId, int? companyId) =>
        ReadAsync(period, clientId, companyId, new HallOfFameBoardsDTO(), LoadBoardsAsync);

    // Reads one part of the Hall of Fame through the cache. nothing is what a caller asking for
    // another company's gets.
    private async Task<Result<T>> ReadAsync<T>(HallOfFamePeriod period, Guid? clientId, int? companyId, T nothing, Func<DateTime?, Guid?, int?, Task<T>> load) where T : class
    {
        try
        {
            DateTime? fromUtc = period.ToUtcLowerBound(_timeProvider.GetUtcNow().UtcDateTime);

            if (_tenant is not null && !_tenant.IsSystem)
            {
                // A signed-in caller only ever sees their own company's games - the tenant filter
                // already guarantees that - so their own company is the only safe cache key. Keying
                // on the companyId they passed would hand them another company's cached rows.
                if (_tenant.CompanyId is not int tenantCompanyId || (companyId.HasValue && companyId.Value != tenantCompanyId))
                {
                    return Result<T>.Ok(nothing);
                }

                companyId = tenantCompanyId;
            }

            if (companyId is not int effectiveCompanyId)
            {
                // System caller with no company: every company's games. No widget asks for this,
                // and it has no single company to invalidate it by, so it isn't cached. (Signed-in
                // callers never get here, so the unfiltered context can't leak to them.)
                return Result<T>.Ok(await load(fromUtc, clientId, null));
            }

            return Result<T>.Ok(await _hallOfFameCache.GetOrLoadAsync(effectiveCompanyId, clientId, fromUtc,
                () => load(fromUtc, clientId, effectiveCompanyId)));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the Hall of Fame for period {Period}", period);

            return Result<T>.Fail($"Failed to load the Hall of Fame: {ex.Message}");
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
                _hallOfFameCache.Invalidate(game.CompanyId);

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

    public async Task<Result<IReadOnlyList<HallOfFameEntryDTO>>> GetTopScoresAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId) =>
        Places(await GetBoardsAsync(period, clientId, companyId), x => x.TopScores, take);

    public async Task<Result<IReadOnlyList<HallOfFameEntryDTO>>> GetTopAccuracyAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId) =>
        Places(await GetBoardsAsync(period, clientId, companyId), x => x.TopAccuracy, take);

    public Task<Result<IReadOnlyList<HallOfFameTeamTotalDTO>>> GetTopTeamTotalsAsync(HallOfFamePeriod period, Guid? clientId, int? companyId) =>
        ReadAsync<IReadOnlyList<HallOfFameTeamTotalDTO>>(period, clientId, companyId, [], LoadTeamTotalsAsync);

    // The cached boards are always the full length, so screens showing different numbers of places
    // share one load.
    private static Result<IReadOnlyList<HallOfFameEntryDTO>> Places(Result<HallOfFameBoardsDTO> result, Func<HallOfFameBoardsDTO, IReadOnlyList<HallOfFameEntryDTO>> board, int take) =>
        result.Data is HallOfFameBoardsDTO boards
            ? Result<IReadOnlyList<HallOfFameEntryDTO>>.Ok([.. board(boards).Take(take)])
            : Result<IReadOnlyList<HallOfFameEntryDTO>>.Fail(result.Error ?? "Failed to load the Hall of Fame.");

    // The two loads throw on failure rather than returning a Result, so HallOfFameCache never stores
    // a failed one. Unfiltered context on purpose: the result is shared with every circuit, so it
    // mustn't depend on the one that happened to load it. If that circuit closed mid-load its tenant
    // would fail closed and an empty board would be cached for everyone. companyId does the scoping
    // instead.
    private async Task<HallOfFameBoardsDTO> LoadBoardsAsync(DateTime? fromUtc, Guid? clientId, int? companyId)
    {
        await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync();

        List<PlacedEntry> scores = await QueryTopEntriesAsync(ctx, fromUtc, clientId, companyId, orderByAccuracy: false);
        List<PlacedEntry> accuracy = await QueryTopEntriesAsync(ctx, fromUtc, clientId, companyId, orderByAccuracy: true);

        // By today's names, so a correction shows on old scores too. Whatever changes a name, or where
        // a kiosk is, clears the cache.
        GunNameLookup names = await GunNameLookup.LoadAsync(ctx, scores.Concat(accuracy).Select(x => x.ClientId));

        foreach (PlacedEntry placed in scores.Concat(accuracy))
        {
            placed.Entry.PlayerName ??= names.NameOf(placed.ClientId, placed.Entry.GunId);
        }

        return new HallOfFameBoardsDTO
        {
            TopScores = [.. scores.Select(x => x.Entry)],
            TopAccuracy = [.. accuracy.Select(x => x.Entry)]
        };
    }

    // An entry with the kiosk it was played on, which decides its gun's name.
    private sealed record PlacedEntry(Guid ClientId, HallOfFameEntryDTO Entry);

    private static async Task<List<PlacedEntry>> QueryTopEntriesAsync(ApplicationDbContext ctx, DateTime? fromUtc, Guid? clientId, int? companyId, bool orderByAccuracy)
    {
        IQueryable<GameResultPlayerScore> query = BuildScoreQuery(ctx, fromUtc, clientId, companyId);

        // Ties break on the other metric, then on recency, so the board is stable between
        // refreshes rather than reshuffling equal rows on every reload.
        IOrderedQueryable<GameResultPlayerScore> orderedQuery = orderByAccuracy
            ? query.OrderByDescending(x => x.Accuracy).ThenByDescending(x => x.Score)
            : query.OrderByDescending(x => x.Score).ThenByDescending(x => x.Accuracy);

        return await orderedQuery
            .ThenByDescending(x => x.GameResult!.PlayedAtUtc)
            .Take(IGameResultService.MaxHallOfFamePlaces)
            .Select(x => new PlacedEntry(x.GameResult!.ClientId, new HallOfFameEntryDTO
            {
                GunId = x.GunId,
                PlayerName = x.PlayerName,
                Score = x.Score,
                Accuracy = x.Accuracy,
                Team = x.Team,
                PlayedAtUtc = x.GameResult.PlayedAtUtc
            }))
            .ToListAsync();
    }

    private async Task<IReadOnlyList<HallOfFameTeamTotalDTO>> LoadTeamTotalsAsync(DateTime? fromUtc, Guid? clientId, int? companyId)
    {
        await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync();

        return await BuildScoreQuery(ctx, fromUtc, clientId, companyId)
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
    }

    // No Include: every query that uses this ends in a projection, which reads GameResult through
    // the join anyway.
    private static IQueryable<GameResultPlayerScore> BuildScoreQuery(ApplicationDbContext ctx, DateTime? fromUtc, Guid? clientId, int? companyId)
    {
        IQueryable<GameResultPlayerScore> query = ctx.GameResultPlayerScores
            .AsNoTracking()
            .TagWith("Hall of Fame player scores with their game, for the chosen period and scope")
            .TagWithCallSite();

        if (fromUtc.HasValue)
        {
            query = query.Where(x => x.GameResult!.PlayedAtUtc >= fromUtc.Value);
        }

        // A null clientId is venue-wide. There is no per-location variant: the board is either one
        // kiosk's or the whole company's.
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
