using Lanyard.Infrastructure.DataAccess;

namespace Lanyard.Application.Services.Parties;

/// <summary>Venue-local days at a location that have had a party added, changed or taken off.</summary>
public record PartyRoomDays(int LocationId, IReadOnlyCollection<DateOnly> Days);

/// <summary>The one place that sets party rooms automatically, for the booking form and the import alike.</summary>
public interface IPartyRoomAssigner
{
    /// <summary>
    /// Saves the context, setting the rooms on these days first. Call it instead of SaveChanges. Only one
    /// save at a time sets a location's rooms, so two people booking together don't get the same one.
    /// Where automatic rooms are off it only saves, and trouble setting rooms never stops the save.
    /// </summary>
    Task SaveAsync(ApplicationDbContext ctx, IReadOnlyCollection<PartyRoomDays> changed, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the context, then sets the rooms for every coming party at the location. For a change that
    /// affects them all, such as the setting itself. <paramref name="startAgain"/> works them out afresh;
    /// without it, parties stay in the rooms they have where they still can. Both are saved or neither:
    /// trouble setting rooms throws.
    /// </summary>
    Task SaveAndPlaceAllAsync(ApplicationDbContext ctx, int locationId, bool startAgain, CancellationToken cancellationToken = default);
}
