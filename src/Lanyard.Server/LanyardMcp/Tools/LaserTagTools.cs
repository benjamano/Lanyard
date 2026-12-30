using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record LaserScore(int Gun, string? Name, string? Team, int Score, int Accuracy);

public record LiveLaserGame(
    Guid KioskId, string KioskName, string Status, int SecondsLeft, int TotalSeconds, int Players, string? Mode, string? ScoresMode, string ReportedAt, bool Replay, List<LaserScore> Scores);

public record PastLaserGame(
    Guid Id, string StartedAt, bool StartIsEstimate, string EndedAt, int Players, bool Solo, bool Draw, string? WinningTeam, int? WinningGun, string? WinnerName, int WinningScore);

public record LaserGames(List<LiveLaserGame> Now, List<PastLaserGame> Recent);

public record LaserRecord(int Gun, string? Name, int Score, int Accuracy, string? Team, string PlayedAt);

public record LaserTeamTotal(string Team, int TotalScore, int Games);

public record LaserLeaderboard(string Period, List<LaserRecord> TopScores, List<LaserRecord> TopAccuracy, List<LaserTeamTotal> TeamTotals);

// What the laser tag dashboard widgets show. Those who build dashboards can put any of the company's
// kiosks on one; other people only see the dashboards made for them.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class LaserTagTools(IGameResultService results, IClientService clients, ILaserGameStatusStore live, AgentKiosks kiosks)
{
    private const int MaxGames = 50;
    private const int MaxRecords = IGameResultService.MaxHallOfFamePlaces;

    [McpServerTool(Name = "lanyard_laser_games", Title = "Laser tag games", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Laser tag games being played now with their scores and, for one kiosk, its last finished games. Between games, the mode and total seconds are what the control box is set to for the next game, and the scores are the last game's, played in scoresMode.")]
    public async Task<LaserGames> GamesAsync(
        [Description("The kiosk that reads the games. Leave out for what's on now at every kiosk.")] Guid? kioskId = null,
        [Description("Finished games to give, 1 to 50.")] int take = 10)
    {
        if (kioskId is Guid wanted)
        {
            await kiosks.RequireAsync(wanted);
        }

        List<ClientConnectedWithCapabilitiesDTO> mine = [.. AgentCaller.Unwrap(await clients.GetClientsWithCapabilitiesAsync())
            .Where(x => kioskId is null || x.Id == kioskId).OrderBy(x => x.Name)];

        List<LiveLaserGame> now = [];

        // The store holds every company's games, so it's only asked about these kiosks.
        foreach (ClientConnectedWithCapabilitiesDTO kiosk in mine)
        {
            if (live.TryGetStatus(kiosk.Id, out LaserGameStatusDTO? status) && status is not null)
            {
                now.Add(Describe(kiosk, status));
            }
        }

        IReadOnlyList<RecentGameDTO> recent = kioskId is Guid id
            ? AgentCaller.Unwrap(await results.GetRecentGamesAsync(id, Math.Clamp(take, 1, MaxGames), companyId: null))
            : [];

        return new LaserGames(now, [.. recent.Select(x => new PastLaserGame(
            x.Id, AgentKiosks.Local(x.StartedAtUtc), x.StartIsEstimate, AgentKiosks.Local(x.EndedAtUtc), x.PlayerCount, x.IsSolo, x.IsDraw,
            x.WinningTeam?.ToString(), x.WinningGunId, x.WinningGunName, x.WinningScore))]);
    }

    [McpServerTool(Name = "lanyard_laser_leaderboard", Title = "Laser tag leaderboard", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The best scores, best accuracy and team totals, as the Hall of Fame shows them. Accuracy is a percentage.")]
    public async Task<LaserLeaderboard> LeaderboardAsync(
        [Description("Today, ThisWeek, ThisMonth or AllTime.")] string period = nameof(HallOfFamePeriod.ThisWeek),
        [Description("Leave out for all your company's kiosks.")] Guid? kioskId = null,
        [Description("1 to 20")] int take = 5)
    {
        HallOfFamePeriod when = AgentCaller.ParseEnum<HallOfFamePeriod>(period, nameof(period));
        int count = Math.Clamp(take, 1, MaxRecords);

        if (kioskId is Guid wanted)
        {
            await kiosks.RequireAsync(wanted);
        }

        return new LaserLeaderboard(when.ToString(),
            [.. AgentCaller.Unwrap(await results.GetTopScoresAsync(when, count, kioskId, companyId: null)).Select(Describe)],
            [.. AgentCaller.Unwrap(await results.GetTopAccuracyAsync(when, count, kioskId, companyId: null)).Select(Describe)],
            [.. AgentCaller.Unwrap(await results.GetTopTeamTotalsAsync(when, kioskId, companyId: null)).Select(x => new LaserTeamTotal(x.Team.ToString(), x.TotalScore, x.GameCount))]);
    }

    private static LiveLaserGame Describe(Client kiosk, LaserGameStatusDTO x)
    {
        // The kiosk only reports now and then; the widgets count down from its last report too.
        int since = x.Status == GameStatus.InGame ? (int)Math.Max(0, (DateTime.UtcNow - x.LastUpdateUtc).TotalSeconds) : 0;

        return new LiveLaserGame(kiosk.Id, kiosk.Name, x.Status.ToString(), Math.Max(0, x.TimeRemainingSeconds - since), x.TotalTimeSeconds, x.PlayerCount,
            x.GameMode?.ToString(), x.ModeOfScores()?.ToString(), AgentKiosks.Local(x.LastUpdateUtc), x.IsReplay,
            [.. x.PlayerScores.OrderByDescending(s => s.Score).Select(s => new LaserScore(s.GunId, s.GunName, s.Team?.ToString(), s.Score, s.Accuracy))]);
    }

    private static LaserRecord Describe(HallOfFameEntryDTO x) => new(x.GunId, x.PlayerName, x.Score, x.Accuracy, x.Team?.ToString(), AgentKiosks.Local(x.PlayedAtUtc));
}

public record LaserGunName(
    [property: Description("1 to 999")] int Gun,
    [property: Description("Up to 12 characters. An empty string clears the name.")] string Name);

public record LaserGuns(int? LocationId, string LocationName, IReadOnlyList<LaserGunName> Guns);

// Gun names, from the kiosk's settings page: Admin only. They belong to the kiosk's location.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class LaserGunTools(IGunNameService gunNames, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_laser_guns_list", Title = "List laser guns", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The laser guns at a kiosk's location and their names. A gun that has played lately but has no name is listed with an empty one.")]
    public async Task<LaserGuns> ListAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);

        return Describe(AgentCaller.Unwrap(await gunNames.GetForKioskAsync(kioskId)));
    }

    [McpServerTool(Name = "lanyard_laser_guns_name", Title = "Name laser guns", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Names laser guns at a kiosk's location. Guns you leave out keep their names. The names show on the scoreboards in the venue straight away.")]
    public async Task<LaserGuns> NameAsync(Guid kioskId, LaserGunName[] guns)
    {
        await kiosks.RequireAsync(kioskId);
        GunNameSheet saved = AgentCaller.Unwrap(await gunNames.GetForKioskAsync(kioskId));

        if (saved.LocationId is null)
        {
            throw new McpException("Give the kiosk a location first. Gun names are kept for the location.");
        }

        GunNameSheet wanted = guns.Aggregate(saved, (sheet, gun) => sheet.With(gun.Gun, gun.Name ?? string.Empty));
        AgentCaller.Unwrap(await gunNames.SaveAsync(kioskId, saved, wanted));

        return Describe(AgentCaller.Unwrap(await gunNames.GetForKioskAsync(kioskId)));
    }

    private static LaserGuns Describe(GunNameSheet x) => new(x.LocationId, x.LocationName, [.. x.Guns.Select(g => new LaserGunName(g.Number, g.Name))]);
}
