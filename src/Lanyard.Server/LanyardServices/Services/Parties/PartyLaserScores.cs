using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

/// <summary>The best scores across all of a party's laser games, for its certificates.</summary>
public static class PartyLaserScores
{
    /// <summary>
    /// Each gun's best score, highest first, and the top of each team in the games that had teams. A tie for
    /// top of a team gives both. No score, or less than none, isn't one to print.
    /// </summary>
    public static (List<PartyGunScore> Guns, List<PartyGunScore> Teams) Best(IReadOnlyCollection<GameResult> games, GunNameLookup names)
    {
        var scores = games
            .Where(x => x.PlayerScores.Count > 0)
            .Select(x => (Game: x, IsSolo: GameResultService.IsSoloGame(x.GameMode, x.PlayerScores.Select(y => y.Team))))
            .SelectMany(x => x.Game.PlayerScores
                .Where(y => y.Score > 0)
                .Select(y => (Kiosk: x.Game.ClientId, x.Game.PlayedAtUtc,
                    Score: new PartyGunScore(x.Game.Id, y.GunId, GunLabel.For(y.GunId, names.NameOf(x.Game.ClientId, y.GunId)), y.Score, x.IsSolo ? null : y.Team))))
            .OrderByDescending(x => x.Score.Score)
            .ThenBy(x => x.PlayedAtUtc)
            .ThenBy(x => x.Score.GunNumber)
            .ToList();

        return (
            [.. scores.DistinctBy(x => (x.Kiosk, x.Score.GunNumber)).Select(x => x.Score)],
            [.. scores
                .Where(x => x.Score.Team is not null)
                .GroupBy(x => x.Score.Team)
                .OrderBy(x => x.Key)
                .SelectMany(team => team.Where(x => x.Score.Score == team.First().Score.Score).DistinctBy(x => (x.Kiosk, x.Score.GunNumber)))
                .Select(x => x.Score)]);
    }
}
