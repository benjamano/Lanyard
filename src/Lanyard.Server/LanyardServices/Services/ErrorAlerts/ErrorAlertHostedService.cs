using System.Globalization;
using Lanyard.Application.Services.Common;
using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.Notifications;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lib.Net.Http.WebPush;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services.ErrorAlerts;

/// <summary>
/// Pushes to every Platform Admin's phone when errors jump (<see cref="ErrorAlertOptions"/>), then
/// stays quiet for a while. The alert says how many errors and what kind, and nothing from them.
/// It goes straight to <see cref="IPushSender"/> rather than through the notification queue, which
/// may be backed up in the same trouble, and so has no topic to switch off on the account page.
/// </summary>
/// <remarks>
/// It can't help when the whole site is down; an outside monitor watching /health does that.
/// Each copy of the server counts its own errors and keeps its own quiet period. With two copies,
/// each could send one alert, and errors shared between them need to be twice as many to set one off.
/// A restart forgets both, so errors that carry on after it can alert again within the quiet period.
/// </remarks>
public class ErrorAlertHostedService(
    ErrorTally tally,
    ISystemDbContextFactory factory,
    IServiceScopeFactory scopeFactory,
    IOptions<ErrorAlertOptions> options,
    IOptions<EmailOptions> emailOptions,
    TimeProvider timeProvider,
    ILogger<ErrorAlertHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    private readonly ErrorTally _tally = tally;
    private readonly ISystemDbContextFactory _factory = factory;
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly ErrorAlertOptions _options = options.Value;
    private readonly EmailOptions _emailOptions = emailOptions.Value;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<ErrorAlertHostedService> _logger = logger;

    private DateTimeOffset? _lastAlert;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (MistypedSetting setting in _options.Mistyped)
        {
            _logger.LogWarning("The setting {Setting} can't be read, so {Used} is used instead", setting.Name, setting.Used);
        }

        if (!_options.Enabled)
        {
            _logger.LogInformation("Error alerts are turned off (ErrorAlerts:Enabled)");
            return;
        }

        _logger.LogInformation("ErrorAlertHostedService started ({Errors} errors in {Window}, then quiet for {Quiet})",
            _options.Threshold, _options.Window, _options.Quiet);

        try
        {
            using PeriodicTimer timer = new(CheckInterval, _timeProvider);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await CheckAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <summary>Sends an alert if one is due. Returns whether it reached anyone.</summary>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();

        if (_lastAlert is DateTimeOffset last && now - last < _options.Quiet)
        {
            return false;
        }

        ErrorCount errors = _tally.Read();

        if (errors.Count < _options.Threshold)
        {
            return false;
        }

        // Nothing that goes wrong from here on is counted.
        using IDisposable quiet = ErrorTally.DoNotCount();

        try
        {
            List<string> adminIds = await GetPlatformAdminIdsAsync(cancellationToken);

            using IServiceScope scope = _scopeFactory.CreateScope();
            IPushSender sender = scope.ServiceProvider.GetRequiredService<IPushSender>();
            PushContent content = BuildAlert(errors);
            int delivered = 0;

            foreach (string adminId in adminIds)
            {
                delivered += (await sender.SendToUserAsync(adminId, content, cancellationToken: cancellationToken)).Delivered;
            }

            // The quiet period only starts once somebody has been told. Until then every check tries
            // again: the sender reports a database that failed half way the same as having no devices.
            if (delivered == 0)
            {
                _logger.LogWarning("{Count} errors logged in {Window}, but the alert reached nobody: {Admins} platform admins, push configured: {IsConfigured}",
                    errors.Count, _options.Window, adminIds.Count, sender.IsConfigured);

                return false;
            }

            _lastAlert = now;
            _logger.LogInformation("{Count} errors logged in {Window}; alert sent to {Delivered} devices", errors.Count, _options.Window, delivered);

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Usually the database being down, which is also why there are errors. Tried again at the
            // next check, for as long as there are enough of them.
            _logger.LogWarning(ex, "Couldn't send an error alert");

            return false;
        }
    }

    private async Task<List<string>> GetPlatformAdminIdsAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

        // Locked accounts are left in: five wrong passwords lock one for a quarter of an hour, so
        // leaving them out would let anybody who knows a username silence the alerts.
        return await (
                from userRole in ctx.UserRoles.AsNoTracking()
                join role in ctx.Roles on userRole.RoleId equals role.Id
                where role.Name == LanyardRoles.PlatformAdmin
                    && role.IsActive
                    && userRole.UserId != ApplicationDbContext.SystemDeletedUserPlaceholderId
                select userRole.UserId)
            .TagWith("Ids of the platform admins, to tell them that errors have jumped")
            .TagWithCallSite()
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    private PushContent BuildAlert(ErrorCount errors)
    {
        // Says which site, as staging and the live one can both reach the same phone.
        string title = Uri.TryCreate(_emailOptions.PublicBaseUrl, UriKind.Absolute, out Uri? site) ? $"Errors on {site.Host}" : "Errors on Lanyard";

        string count = errors.Count >= ErrorTally.Most
            ? $"At least {ErrorTally.Most.ToString("N0", CultureInfo.InvariantCulture)} errors"
            : errors.Count == 1 ? "1 error" : $"{errors.Count.ToString("N0", CultureInfo.InvariantCulture)} errors";
        int minutes = (int)_options.Window.TotalMinutes;
        string body = $"{count} in the last {(minutes == 1 ? "minute" : $"{minutes} minutes")}.";

        if (errors.MostCommon is not null)
        {
            body += $" Most common: {errors.MostCommon}.";
        }

        return new PushContent(title, body, "/", "server-errors", PushMessageUrgency.High, TimeSpan.FromHours(12))
        {
            FailuresCountAgainstDevice = false
        };
    }
}
