using Lanyard.Infrastructure.DTO;

namespace Lanyard.App.Components.Clients;

/// <summary>
/// What can be done to a kiosk besides changing its settings: the buttons on its row on the Kiosks
/// page, and at the top of its own page.
/// </summary>
public interface IKioskActions
{
    /// <summary>True when they went ahead, whether or not the kiosk accepted it.</summary>
    Task<bool> RestartAsync(ClientConnectedWithCapabilitiesDTO kiosk);

    /// <summary>Has the kiosk fetch the version it should be on now, instead of when it next restarts.</summary>
    Task UpdateNowAsync(Guid clientId);

    /// <summary>The classic look's window for the log. In the new look it's a section of the kiosk's page.</summary>
    Task OpenDiagnosticsAsync(ClientConnectedWithCapabilitiesDTO kiosk);
    Task OpenScreensAsync(ClientConnectedWithCapabilitiesDTO kiosk);
    Task OpenCameraAsync(ClientConnectedWithCapabilitiesDTO kiosk);
    Task OpenSelfTestAsync(ClientConnectedWithCapabilitiesDTO kiosk);
    Task OpenPacketCaptureAsync(ClientConnectedWithCapabilitiesDTO kiosk);
    Task IdentifyDisplaysAsync(ClientConnectedWithCapabilitiesDTO kiosk);
}
