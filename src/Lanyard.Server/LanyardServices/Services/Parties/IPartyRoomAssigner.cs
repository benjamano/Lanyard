using Lanyard.Infrastructure.DataAccess;

namespace Lanyard.Application.Services.Parties;

/// <summary>The one place that sets party rooms automatically, for the booking form and the import alike.</summary>
public interface IPartyRoomAssigner
{
    /// <summary>
    /// Sets the rooms on these venue-local days, going by the bookings as the context has them, saved or
    /// not. Call it just before SaveChanges. Does nothing where automatic rooms are off, and never fails
    /// the caller's save.
    /// </summary>
    Task ApplyAsync(ApplicationDbContext ctx, int locationId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default);
}
