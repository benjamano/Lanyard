namespace Lanyard.Application.Services;

public interface IHallOfFameCache
{
    // Raised with the company whose leaderboards changed, after its cached ones are dropped, so
    // screens can reload straight away instead of waiting for a poll. Comes from any thread.
    event Action<int>? Changed;

    // Returns the cached lists for this exact window, or runs load once and shares the result
    // with every caller asking for the same key meanwhile. A load that throws is not cached.
    // Each T is its own entry, so a screen that never shows team totals never loads them.
    // companyId must be the company the rows were filtered to, never a caller-supplied value
    // that the tenant filter might have overridden - otherwise one company could read another's.
    Task<T> GetOrLoadAsync<T>(int companyId, Guid? clientId, DateTime? fromUtc, Func<Task<T>> load) where T : class;

    // Drops every cached leaderboard for the company (all kiosks and periods) and raises Changed.
    // Call after saving anything a leaderboard shows: the company's game results, the names of its
    // guns, or which location a kiosk is at (which decides whose gun names its scores get).
    void Invalidate(int companyId);
}
