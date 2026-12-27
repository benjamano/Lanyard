using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.DTO.Clients;

public readonly record struct KioskScreenKey(Guid ClientId, int DisplayIndex);

// How sign-in is set up on one kiosk screen that asks for it. Problem is why nobody can sign in on
// it at the moment (no location, unpaired), in words for the screen, or null when they can.
public sealed record KioskSignInScreen(
    KioskScreenKey Key,
    int CompanyId,
    int? LocationId,
    KioskSignInMode Mode,
    bool WithPin,
    bool WithQr,
    int IdleMinutes,
    bool HasInput,
    string? Problem);

// Who is signed in on a screen. DisplayName is for a screen customers may see: "Amy C.".
public sealed record KioskSession(
    Guid SignInId,
    KioskScreenKey Screen,
    int CompanyId,
    int LocationId,
    string UserId,
    string DisplayName,
    KioskSignInMethod Method,
    DateTime StartedAtUtc,
    DateTime IdleEndsAtUtc);
