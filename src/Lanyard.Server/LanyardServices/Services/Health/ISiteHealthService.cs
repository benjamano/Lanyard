namespace Lanyard.Application.Services.Health;

// Whether the site is working, for the signed-out /health pages. Neither method throws.
public interface ISiteHealthService
{
    // The database answers and, if the setting asks for it, holds a real company. The answer is kept
    // for half a minute, so asking often costs the database nothing.
    Task<bool> IsHealthyAsync();

    // True for good once IsHealthyAsync has been true. For Railway, which restarts an app whose check
    // keeps failing: a restart wouldn't mend a database that has gone down.
    Task<bool> HasStartedAsync();
}
