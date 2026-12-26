using Lanyard.Infrastructure.DTO;

namespace Lanyard.Application.Services.LaserGames;

public sealed record SharedGameLink(string Token, DateTime StartedAtUtc, bool StartIsEstimate, DateTime EndedAtUtc);

/// <summary>One gun's result. Team is "red", "green", or "solo" when it has none.</summary>
public sealed record SharedGamePlayer(int Gun, string Label, string Team, int Place, int Score, int Accuracy);

/// <summary>A finished game as a player's phone shows it. Players are best first.</summary>
public sealed record SharedGame(
    string Venue,
    DateTime StartedAtUtc,
    bool StartIsEstimate,
    bool IsSolo,
    string Result,
    int Red,
    int Green,
    IReadOnlyList<SharedGamePlayer> Players)
{
    /// <summary>All zeros is a kiosk that doesn't report accuracy.</summary>
    public bool HasAccuracy => Players.Any(x => x.Accuracy > 0);
}

/// <summary>
/// Laser tag results on players' phones. A link opens a game, never a person: nobody's name is known
/// or asked for, and a player picks out their own result by the gun they had.
/// </summary>
public interface ILaserGameShareService
{
    /// <summary>The link to one of a company's games. Ok(null) when it can't be opened on a phone.</summary>
    Task<Result<SharedGameLink?>> GetLinkAsync(Guid gameResultId, int companyId);

    /// <summary>
    /// The game a link opens. Ok(null) when it's unknown, over a year old, or its location has phone
    /// results switched off: the caller must not say which.
    /// </summary>
    Task<Result<SharedGame?>> GetGameAsync(string token);
}
