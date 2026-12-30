using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;

namespace Lanyard.Application.Services.Clients;

/// <summary>Reads and saves everything on a kiosk's settings page as one set of values.</summary>
public interface IKioskSettingsService
{
    Task<Result<KioskSettingsView>> GetAsync(Guid clientId);

    /// <summary>
    /// Saves only what differs between <paramref name="saved"/> and <paramref name="wanted"/>, so a
    /// change made somewhere else since the page opened isn't written over. Nothing is saved while a
    /// field is wrong. If one part can't be saved the others still are.
    /// </summary>
    Task<KioskSettingsSaveResult> SaveAsync(Guid clientId, KioskSettingsView view, KioskSettingsValues saved, KioskSettingsValues wanted);
}
