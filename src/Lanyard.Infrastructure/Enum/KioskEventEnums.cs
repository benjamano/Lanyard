namespace Lanyard.Infrastructure.Enum;

// Stored as numbers: never renumber.
public enum KioskEventKind
{
    Connected = 1,
    Disconnected = 2,
    AppRestarted = 3,
    PcRestarted = 4,
    VersionChanged = 5,
    CameraLost = 6,
    CameraBack = 7,
    ScreenStarted = 8,
    ScreenStopped = 9,
    GameStarted = 10,
    GameEnded = 11,

    // A show's scene should have set off lights, a clip or music, and it didn't happen.
    CueFailed = 12
}

public enum KioskEventCause
{
    // Lanyard's own server restarted, so the kiosk isn't at fault.
    ServerRestarted = 1,

    Requested = 2,

    // The kiosk's own restart schedule.
    Scheduled = 3,

    Unexpected = 4,
    Update = 5,
    Closed = 6
}
