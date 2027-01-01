using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Parties;

// A booking's UpdateDate is checked as it's saved (see ApplicationDbContext), so a save based on an old
// copy fails instead of undoing someone else's change.
internal static class PartySaves
{
    private const int Tries = 5;

    /// <summary>
    /// Does it again when somebody else changed a booking first. Each try must load the bookings afresh from
    /// a new context, and do nothing after the save that mustn't be done twice.
    /// </summary>
    public static async Task<T> RetryAsync<T>(Func<Task<T>> loadAndSave, CancellationToken cancellationToken = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await loadAndSave();
            }
            catch (DbUpdateConcurrencyException) when (attempt < Tries)
            {
                await Task.Delay(Random.Shared.Next(20, 80) * attempt, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                throw new InvalidOperationException("Someone else is changing the same bookings. Try again.", ex);
            }
        }
    }
}
