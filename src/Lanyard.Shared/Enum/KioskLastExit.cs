namespace Lanyard.Shared.Enum;

/// <summary>Why the kiosk app stopped before the run it's in now. Sent as a number: never renumber.</summary>
public enum KioskLastExit
{
    // It left no note: a crash, being killed, or the PC losing power.
    Unexpected = 1,

    // Someone asked for it from Lanyard, or the kiosk had to be paired again.
    Requested = 2,

    // To install another version of itself.
    Update = 3,

    // Any other orderly close, such as Windows shutting down.
    Closed = 4
}
