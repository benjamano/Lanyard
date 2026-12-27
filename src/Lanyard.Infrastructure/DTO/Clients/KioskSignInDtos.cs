using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Contracts;

namespace Lanyard.Infrastructure.DTO.Clients;

public readonly record struct KioskScreenKey(Guid ClientId, int DisplayIndex);

// How sign-in is set up on one kiosk screen that asks for it. Problem is why nobody can sign in on
// it at the moment (no location, unpaired), in words for the screen, or null when they can.
public sealed record KioskSignInScreen(
    KioskScreenKey Key,
    string KioskName,
    string? LocationName,
    int CompanyId,
    int? LocationId,
    KioskSignInMode Mode,
    bool WithPin,
    bool WithQr,
    int IdleMinutes,
    bool HasInput,
    string? Problem)
{
    // The times without use an Admin can choose from.
    public static readonly IReadOnlyList<int> IdleChoices = [1, 2, 5, 10, 15, 30];

    // Older kiosk apps close these screens when they lose the server, which shows the Windows desktop.
    public const string MinimumClientVersion = "1.0.56";

    public static bool IsSupportedBy(string? reportedClientVersion) =>
        ClientVersionFormat.TryNormalize(reportedClientVersion, out string version) && ClientVersionFormat.Compare(version, MinimumClientVersion) >= 0;

    public string Place => LocationName is null ? KioskName : $"{KioskName}, {LocationName}";
}

// Which kiosk a scanned QR code signs in on, for the phone to name before anything happens.
public sealed record KioskQrPlace(string KioskName, string? LocationName);

// Somebody's sign-in as their own phone shows it. HasInput is false on a screen with no touchscreen or
// mouse, where the phone is the only thing that can sign them out or keep them signed in.
public sealed record KioskPhoneSignIn(
    Guid SignInId,
    KioskScreenKey Screen,
    string KioskName,
    string? LocationName,
    bool HasInput,
    DateTime StartedAtUtc,
    DateTime IdleEndsAtUtc);

// How staff sign-in is set up on a kiosk, to save. Screens left out keep theirs.
public sealed record KioskSignInChoices(bool Enabled, bool WithPin, bool WithQr, int IdleMinutes, IReadOnlyList<KioskScreenSignIn> Screens);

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

// Somebody signing in or out on a kiosk, or something they did there. Name is null when nobody was signed in.
public sealed record KioskLogEntry(DateTime AtUtc, int DisplayIndex, string? Name, string What);

// A kiosk's Sign-in page: who is signed in now, and what happened lately, newest first.
public sealed record KioskSignInLog(IReadOnlyList<KioskSession> SignedIn, IReadOnlyList<KioskLogEntry> Recent, bool HasMore);
