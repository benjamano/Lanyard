using Lanyard.Application.Services.Common;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services.Health;

// A singleton, so that everyone who asks shares one answer.
public class SiteHealthService(
    ISystemDbContextFactory factory,
    IOptions<SiteHealthOptions> options,
    TimeProvider timeProvider,
    ILogger<SiteHealthService> logger) : ISiteHealthService
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);

    private readonly ISystemDbContextFactory _factory = factory;
    private readonly SiteHealthOptions _options = options.Value;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<SiteHealthService> _logger = logger;

    private readonly Lock _gate = new();
    private Task<bool>? _check;
    private DateTimeOffset _checkedAt;
    private bool? _lastAnswer;
    private volatile bool _hasStarted;

    // Shorter than a monitor waits for a page. Settable so tests don't sleep.
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    public Task<bool> IsHealthyAsync()
    {
        lock (_gate)
        {
            // A check that's still running is shared, not started again.
            if (_check is null || (_check.IsCompleted && _timeProvider.GetUtcNow() - _checkedAt >= KeepFor))
            {
                _check = Task.Run(CheckAsync);
            }

            return _check;
        }
    }

    public async Task<bool> HasStartedAsync()
    {
        if (!_hasStarted && await IsHealthyAsync())
        {
            _hasStarted = true;
        }

        return _hasStarted;
    }

    private async Task<bool> CheckAsync()
    {
        // Only at the first check.
        if (_lastAnswer is null)
        {
            foreach (MistypedSetting setting in _options.Mistyped)
            {
                _logger.LogWarning("The setting {Setting} can't be read, so {Used} is used instead", setting.Name, setting.Used);
            }
        }

        bool healthy = false;
        Exception? error = null;

        try
        {
            using CancellationTokenSource timeout = new(Timeout);

            // WaitAsync as well as the token, for a connection that hangs without noticing the token.
            healthy = await AskDatabaseAsync(timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        // Only when it changes, or an outage would fill the log.
        if (healthy != _lastAnswer)
        {
            if (healthy)
            {
                _logger.LogInformation("The site is healthy");
            }
            else if (error is not null)
            {
                _logger.LogWarning(error, "The site isn't healthy: the database check failed");
            }
            else
            {
                _logger.LogWarning("The site isn't healthy: the database has no company that anyone works at");
            }
        }

        _lastAnswer = healthy;
        _checkedAt = _timeProvider.GetUtcNow();

        return healthy;
    }

    private async Task<bool> AskDatabaseAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

        // Start-up gives an empty database a company, two locations and an admin of its own
        // (DatabaseSeeder), so a company only counts as real once somebody else works there.
        bool hasRealCompany = await ctx.UserLocationMemberships
            .AsNoTracking()
            .TagWith("Whether anyone Lanyard didn't create works at an open, non-demo company, for the health page")
            .TagWithCallSite()
            .AnyAsync(x => x.UserId != ApplicationDbContext.SeedAdminUserId
                && x.UserId != ApplicationDbContext.SystemDeletedUserPlaceholderId
                && x.Location!.IsActive
                && x.Location.Company!.IsActive
                && !x.Location.Company.IsDemo, cancellationToken);

        return hasRealCompany || !_options.RequireRealCompany;
    }
}
