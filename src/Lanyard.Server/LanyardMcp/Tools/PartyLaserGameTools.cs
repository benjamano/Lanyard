using System.ComponentModel;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PartyLaserGameInfo(
    Guid GameId, string Started, string Result, int Players,
    [property: Description("Lanyard added it, not a person.")] bool AddedAutomatically,
    [property: Description("Other parties it's added to. Parties can share a game.")] IReadOnlyList<string> AlsoAt);

public record PartyGunScoreInfo(Guid GameId, int GunNumber, string Gun, int Score, string? Team);

public record PartyLaserGamesInfo(
    Guid PartyId,
    List<PartyLaserGameInfo> Added,
    [property: Description("Games it probably played, not added yet.")] List<PartyLaserGameInfo> Suggested,
    [property: Description("Everything else played while it was here.")] List<PartyLaserGameInfo> OtherGames,
    [property: Description("More than one when guns tie.")] List<PartyGunScoreInfo> TopScore,
    [property: Description("Each gun's best score in the games added. Lanyard doesn't know who had which gun.")] List<PartyGunScoreInfo> Guns,
    [property: Description("Until then the scores can still change and certificates can't be printed.")] string? ScoresFinalAt);

// Laser games on Party day and a party's page, for every member of staff at its location. The service
// checks the location.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.Parties)]
public class PartyLaserGameTools(IPartyLaserGameService laserGames, IPartyDocumentService documents, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_party_laser_games_get", Title = "A party's laser games", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The laser games added to a party, the ones it probably played, and its top scores by gun. Which games a party played is deleted 30 days after it.")]
    public async Task<PartyLaserGamesInfo> GetAsync(Guid partyId) =>
        Describe(AgentCaller.Unwrap(await laserGames.GetAsync(await caller.GetScopeAsync(), partyId)));

    [McpServerTool(Name = "lanyard_party_laser_games_add", Title = "Add laser games to a party", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Says a party played these games. There's no limit on how many, and a game can be at more than one party.")]
    public async Task<PartyLaserGamesInfo> AddAsync(Guid partyId, [Description("gameId from lanyard_party_laser_games_get.")] Guid[] gameIds) =>
        Describe(AgentCaller.Unwrap(await laserGames.AddAsync(await caller.GetScopeAsync(), partyId, gameIds, await caller.GetUserIdAsync())));

    [McpServerTool(Name = "lanyard_party_laser_games_remove", Title = "Take laser games off a party", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes games off a party. The games and their scores are kept, and Lanyard won't add them back by itself. You can add them again.")]
    public async Task<PartyLaserGamesInfo> RemoveAsync(Guid partyId, [Description("gameId from lanyard_party_laser_games_get.")] Guid[] gameIds) =>
        Describe(AgentCaller.Unwrap(await laserGames.RemoveAsync(await caller.GetScopeAsync(), partyId, gameIds, await caller.GetUserIdAsync())));

    [McpServerTool(Name = "lanyard_party_certificate", Title = "Print a laser tag certificate", ReadOnly = true, OpenWorld = false)]
    [Description("A PDF certificate with a gun's name and score, from the games added to a party. The player's name is a blank line to write on by hand. If guns tie, there's one each.")]
    public async Task<List<ContentBlock>> CertificateAsync(
        Guid partyId,
        CancellationToken cancellationToken,
        [Description("TopScore, TopOfEachTeam or OneGun")] string certificateFor = nameof(PartyCertificateFor.TopScore),
        [Description("For OneGun: gameId from the gun list.")] Guid? gameId = null,
        [Description("For OneGun: gunNumber from the gun list.")] int? gunNumber = null)
    {
        PartyCertificateChoice choice = new(AgentCaller.ParseEnum<PartyCertificateFor>(certificateFor, nameof(certificateFor)), gameId, gunNumber);
        PartyDocument document = AgentCaller.Unwrap(await documents.BuildCertificateAsync(await caller.GetScopeAsync(), partyId, choice, cancellationToken));

        return AgentFile.From(document.FileName, "application/pdf", document.Pdf);
    }

    private static PartyLaserGamesInfo Describe(PartyLaserGames x) => new(
        x.PartyId, Describe(x.Added), Describe(x.Suggested), Describe(x.Others), Describe(x.TopScores), Describe(x.Guns), AgentText.DateAndTime(x.ScoresFinalUtc));

    private static List<PartyLaserGameInfo> Describe(IReadOnlyList<PartyLaserGameView> games) =>
        [.. games.Select(x => new PartyLaserGameInfo(x.GameId, AgentText.DateAndTime(x.StartedUtc), x.Result, x.Players, x.IsAutomatic, x.AlsoAt))];

    private static List<PartyGunScoreInfo> Describe(IReadOnlyList<PartyGunScore> scores) =>
        [.. scores.Select(x => new PartyGunScoreInfo(x.GameId, x.GunNumber, x.GunName, x.Score, x.Team?.ToString()))];
}
