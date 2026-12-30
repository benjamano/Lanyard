using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;

namespace Lanyard.Infrastructure.DTO.Parties;

/// <summary>One finished laser game as a party's staff see it. AlsoAt is the other parties it has been added to.</summary>
public record PartyLaserGameView(Guid GameId, DateTime StartedUtc, DateTime EndedUtc, string Result, int Players, bool IsAutomatic, IReadOnlyList<string> AlsoAt);

/// <summary>A gun's best score at a party. Never who had it: Lanyard doesn't know.</summary>
public record PartyGunScore(Guid GameId, int GunNumber, string GunName, int Score, Team? Team = null);

/// <summary>
/// A party's laser games: the ones added to it, the ones it probably played, and everything else played
/// while it was here, each in the order they were played. TopScores has more than one gun when they tie.
/// </summary>
public record PartyLaserGames(
    Guid PartyId,
    int LocationId,
    IReadOnlyList<PartyLaserGameView> Added,
    IReadOnlyList<PartyLaserGameView> Suggested,
    IReadOnlyList<PartyLaserGameView> Others,
    IReadOnlyList<PartyGunScore> TopScores,
    IReadOnlyList<PartyGunScore> TeamTopScores,
    IReadOnlyList<PartyGunScore> Guns,
    DateTime? ScoresFinalUtc)
{
    public bool IsEmpty => Added.Count == 0 && Suggested.Count == 0 && Others.Count == 0;

    /// <summary>Scores can still be corrected just after a game, and a certificate can't be.</summary>
    public bool AreScoresFinal(DateTime nowUtc) => ScoresFinalUtc is null || nowUtc >= ScoresFinalUtc;

    public static PartyLaserGames None(Guid partyId, int locationId) => new(partyId, locationId, [], [], [], [], [], [], null);
}

public enum PartyCertificateFor
{
    TopScore,
    TopOfEachTeam,
    OneGun
}

/// <summary>Whose certificate to print. GameId and GunNumber are only for OneGun.</summary>
public record PartyCertificateChoice(PartyCertificateFor For, Guid? GameId = null, int? GunNumber = null);

/// <summary>What one certificate says. The name is a blank line, written by hand.</summary>
public record PartyCertificate(string Title, string GunName, int Score);

/// <summary>The certificates to print, and only what is needed to print them: no child's name or contact.</summary>
public record PartyCertificates(int CompanyId, int LocationId, DateTime PartyStartUtc, IReadOnlyList<PartyCertificate> Items);

/// <summary>A type of party or hire a location books. HasArena is one that shares the arena with nobody.</summary>
public sealed record PartyLaserType(string Name, PrivateHireKind? HireKind, bool HasArena);

public enum PartyLaserUse
{
    None,
    Suggested,
    Automatic
}

/// <summary>A location's laser tag settings for parties. No words is any type of party.</summary>
public sealed record PartyLaserSettings(string? Words, int GamesPerParty, bool AddAutomatically)
{
    public static PartyLaserSettings From(PartyLocationSettings settings) =>
        new(settings.LaserPartyWords, settings.LaserGamesPerParty, settings.AddLaserGamesAutomatically);
}
