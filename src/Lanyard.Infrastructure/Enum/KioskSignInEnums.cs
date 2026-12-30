namespace Lanyard.Infrastructure.Enum;

// What a kiosk's screen shows while nobody is signed in on it.
public enum KioskSignInMode
{
    // No sign-in on this screen: it shows everything, as every screen did before sign-in existed.
    Off = 0,

    // Nothing but the sign-in itself.
    HideEverything = 1,

    // The dashboard, with only the widgets chosen to show signed out.
    ChosenWidgets = 2
}

// When a widget shows on a kiosk screen that uses KioskSignInMode.ChosenWidgets. Nowhere else.
public enum KioskWidgetAudience
{
    SignedIn = 0,
    Always = 1,
    SignedOut = 2
}

public enum KioskSignInMethod
{
    Pin = 0,
    Qr = 1
}

// Stored on KioskSignIn, so never renumber.
public enum KioskSignInEndReason
{
    SignedOut = 0,

    // Nobody used the screen for the chosen time.
    NotUsed = 1,

    SomebodyElseSignedIn = 2,
    SignedInOnAnotherKiosk = 3,
    ClockedOut = 4,

    // The page closed, reloaded or lost its connection.
    ConnectionLost = 5,

    ServerRestarted = 6,
    TimeLimit = 7,

    // Their account, PIN or password changed, or they no longer work at the kiosk's location.
    AccountChanged = 8,

    // The kiosk's sign-in settings or location changed, or it was unpaired.
    KioskChanged = 9,

    SignedOutByAdmin = 10
}
