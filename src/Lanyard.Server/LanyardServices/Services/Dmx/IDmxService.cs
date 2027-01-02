using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models.Dmx;

/// <summary>
/// The system-level DMX output engine (a singleton). It does not check who is calling: code
/// acting for a signed-in user must use the scoped <see cref="IDmxDeskService"/> instead, which
/// checks the kiosk belongs to the user's company.
/// </summary>
public interface IDmxService
{
    /// <summary>A copy of all 512 channels as they show now, overlays included (zeros for a kiosk it hasn't driven).</summary>
    Task<Result<IEnumerable<DmxChannel>>> GetDmxChannelsAsync(Guid clientId);

    /// <summary>Convenience wrapper over <see cref="UpdateChannelValuesAsync"/> for a single channel.</summary>
    Task UpdateChannelValue(Guid clientId, int channelAddress, byte value);

    /// <summary>
    /// Applies a set of channel values in one go: one state update and one subscriber
    /// notification. Sends to the kiosk are coalesced (latest value per channel, ~40 Hz), so
    /// anything that writes more than one channel at a time should still pass them together.
    /// Addresses outside 1-512 are ignored.
    /// </summary>
    Task UpdateChannelValuesAsync(Guid clientId, IReadOnlyList<DmxChannel> channels);

    /// <summary>
    /// For a level somebody set themselves. The same as <see cref="UpdateChannelValuesAsync"/>, and it also shows
    /// over a momentary scene that's using the channel, until that scene next writes it.
    /// </summary>
    Task SetByHandAsync(Guid clientId, IReadOnlyList<DmxChannel> channels);

    /// <summary>
    /// Shows values over the kiosk's levels without changing them, for a momentary scene. Levels written underneath
    /// meanwhile are kept, and show once the overlay is removed. The overlay started last is on top.
    /// </summary>
    /// <param name="overlayId">New for each run. Later writes with the same id add to it.</param>
    Task SetOverlayAsync(Guid clientId, Guid overlayId, IReadOnlyList<DmxChannel> channels);

    /// <summary>Takes an overlay away: its channels go to whatever is underneath now.</summary>
    Task RemoveOverlayAsync(Guid clientId, Guid overlayId);

    /// <summary>All 512 channels as they are under any overlays.</summary>
    Task<Result<IEnumerable<DmxChannel>>> GetLevelsUnderneathAsync(Guid clientId);

    /// <summary>
    /// Calls <paramref name="handler"/> once per applied batch for this kiosk only, on the
    /// writer's thread - Blazor subscribers must marshal with InvokeAsync. Dispose to stop.
    /// </summary>
    IDisposable SubscribeToClient(Guid clientId, Action<IReadOnlyList<DmxChannel>> handler, Action<DmxOutputState>? onOutputChanged = null);

    /// <summary>
    /// The same for the levels under any overlays, so a momentary scene coming and going isn't a change.
    /// </summary>
    IDisposable SubscribeToLevelsUnderneath(Guid clientId, Action<IReadOnlyList<DmxChannel>> handler);

    /// <summary>Scales the kiosk's dimmable channels (255 = full). Faders keep their programmed levels.</summary>
    Task SetGrandMasterAsync(Guid clientId, byte level);

    /// <summary>Takes every dimmable channel to 0 until released; releasing restores them exactly.</summary>
    Task SetBlackoutAsync(Guid clientId, bool isBlackout);

    Task<DmxOutputState> GetOutputStateAsync(Guid clientId);

    /// <summary>Re-reads which channels master/blackout act on, after the kiosk's fixtures change.</summary>
    Task RefreshPatchAsync(Guid clientId);
}

/// <summary>A kiosk's grand master (0-255) and blackout.</summary>
public sealed record DmxOutputState(byte GrandMaster, bool IsBlackout);
