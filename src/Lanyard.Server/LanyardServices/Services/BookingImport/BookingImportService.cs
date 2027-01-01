using System.Collections.Concurrent;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.BookingImport;

public sealed class BookingImportService : IBookingImportService
{
    public const string Source = "JustStepOnline";
    public const string ImportUserId = "juststep-import";
    public const string AlertUrl = "/manage/booking-import";
    private const string ProtectorPurpose = "BookingImport.Password";
    private const string NoAccess = "You can only manage booking import for your own location.";

    // How far around today the report is pulled: a little history (late changes) and a year ahead.
    private const int WindowBackDays = 7;
    private const int WindowForwardDays = 365;

    // Fallbacks when the report row carries no usable time.
    private static readonly TimeOnly DefaultStart = new(9, 0);
    private static readonly TimeSpan DefaultLength = TimeSpan.FromHours(2);

    // More upcoming parties than this going missing at once is more likely a bad report than cancellations:
    // at least this many, and over one in this many of them.
    private const int TooManyMissing = 5;
    private const int MissingOneIn = 4;

    private const string PasswordUnreadable = "The stored password couldn't be read. Re-enter it on the booking import page.";

    internal static bool IsTooManyMissing(int missing, int upcoming) => missing >= TooManyMissing && missing * MissingOneIn > upcoming;

    // Just Step's oldest tickets, and so the furthest back past sessions go.
    private static readonly DateOnly FirstPastDay = new(2021, 1, 1);

    // Past sessions are read a month at a time with a rest between, to go gently on their server.
    private static readonly TimeSpan PastPause = TimeSpan.FromSeconds(2);

    // The locations bringing past sessions in at the moment.
    private static readonly ConcurrentDictionary<int, bool> _bringingInPast = [];

    private readonly IDbContextFactory<ApplicationDbContext> _factory;
    private readonly ISystemDbContextFactory _systemFactory;
    private readonly IJustStepClient _client;
    private readonly IOperationsAlertWriter _alertWriter;
    private readonly IDataProtector _protector;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BookingImportService> _logger;

    // Optional only so tests can leave it out. An import that moves or cancels parties clears its
    // cache, so party-time automation sees Just Step's changes within a tick.
    private readonly IPartyScheduleProvider? _partySchedule;

    // Optional only so tests can leave it out. After a run that adds, moves, retypes or cancels
    // parties, the days it touched are checked once (not per booking) for party staffing that no
    // longer matches an already-built rota.
    private readonly IPartyStaffingWatch? _staffingWatch;

    // Optional only so tests can leave it out.
    private readonly IPartyRoomAssigner? _roomAssigner;

    public BookingImportService(
        IDbContextFactory<ApplicationDbContext> factory,
        ISystemDbContextFactory systemFactory,
        IJustStepClient client,
        IOperationsAlertWriter alertWriter,
        IDataProtectionProvider dataProtection,
        TimeProvider timeProvider,
        ILogger<BookingImportService> logger,
        IPartyScheduleProvider? partySchedule = null,
        IPartyStaffingWatch? staffingWatch = null,
        IPartyRoomAssigner? roomAssigner = null)
    {
        _partySchedule = partySchedule;
        _staffingWatch = staffingWatch;
        _roomAssigner = roomAssigner;
        _factory = factory;
        _systemFactory = systemFactory;
        _client = client;
        _alertWriter = alertWriter;
        _protector = dataProtection.CreateProtector(ProtectorPurpose);
        _timeProvider = timeProvider;
        _logger = logger;
    }

    private static string DedupKey(int locationId) => $"juststep-import:{locationId}";
    private static string SessionsDedupKey(int locationId) => $"juststep-sessions:{locationId}";

    public async Task<Result<BookingImportSettingsView>> GetSettingsAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<BookingImportSettingsView>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            BookingImportSettings? settings = await ctx.BookingImportSettings
                .AsNoTracking()
                .TagWith("Booking import settings for one location, for the settings screen")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == locationId);

            return Result<BookingImportSettingsView>.Ok(ToView(settings, locationId));
        }
        catch (Exception ex)
        {
            return Result<BookingImportSettingsView>.Fail($"Failed to load booking import settings: {ex.Message}");
        }
    }

    public async Task<Result<BookingImportSettingsView>> SaveSettingsAsync(LocationScope scope, BookingImportSettingsInput input, string actingUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, input.LocationId))
            {
                return Result<BookingImportSettingsView>.Fail(NoAccess);
            }

            string username = input.Username?.Trim() ?? string.Empty;

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // The company filter means a location in another company simply isn't found.
            Location? location = await ctx.Locations.TagWith("Location being configured for import (company filter hides other companies)").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == input.LocationId);
            if (location is null)
            {
                return Result<BookingImportSettingsView>.Fail("That location wasn't found.");
            }

            BookingImportSettings? existing = await ctx.BookingImportSettings.TagWith("Existing import settings for the location, to update or create on save").TagWithCallSite().FirstOrDefaultAsync(x => x.LocationId == input.LocationId);

            if (existing is null)
            {
                existing = new BookingImportSettings { CompanyId = location.CompanyId, LocationId = input.LocationId, Id = Guid.NewGuid() };
                ctx.BookingImportSettings.Add(existing);
            }

            if (!string.IsNullOrWhiteSpace(input.NewPassword))
            {
                existing.PasswordProtected = _protector.Protect(input.NewPassword.Trim());
            }

            // Can't turn it on without something to sign in with.
            if (input.Enabled && (username.Length == 0 || !existing.HasPassword))
            {
                return Result<BookingImportSettingsView>.Fail("Enter the Just Step Online email and password before switching import on.");
            }

            if (input.FrequencyHours is < BookingImportSchedule.MinFrequencyHours or > BookingImportSchedule.MaxFrequencyHours)
            {
                return Result<BookingImportSettingsView>.Fail("Import frequency must be between 1 and 24 hours.");
            }

            if (input.ActiveStartHour is < 0 or > 23 || input.ActiveEndHour is < 1 or > 24 || input.ActiveEndHour <= input.ActiveStartHour)
            {
                return Result<BookingImportSettingsView>.Fail("The 'run between' hours must be a valid daytime window (start before end).");
            }

            existing.Enabled = input.Enabled;
            existing.Username = username;
            existing.FrequencyHours = input.FrequencyHours;
            existing.ActiveStartHour = input.ActiveStartHour;
            existing.ActiveEndHour = input.ActiveEndHour;
            DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
            existing.UpdateDate = now;
            existing.UpdatedByUserId = actingUserId;

            if (!existing.Enabled)
            {
                await BookedSessionImport.HideUpcomingAsync(ctx, input.LocationId, now, CancellationToken.None);
            }

            await ctx.SaveChangesAsync();

            return Result<BookingImportSettingsView>.Ok(ToView(existing, input.LocationId));
        }
        catch (Exception ex)
        {
            return Result<BookingImportSettingsView>.Fail($"Failed to save booking import settings: {ex.Message}");
        }
    }

    public async Task<Result<BookingImportChoicesView>> GetChoicesAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<BookingImportChoicesView>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
            return Result<BookingImportChoicesView>.Ok(await LoadChoicesAsync(ctx, locationId));
        }
        catch (Exception ex)
        {
            return Result<BookingImportChoicesView>.Fail($"Failed to load what to bring in: {ex.Message}");
        }
    }

    public async Task<Result<List<int>>> GetSessionLocationIdsAsync(LocationScope scope)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<int> locations = await (
                    from setting in ctx.BookingImportSettings.AsNoTracking()
                    join location in ctx.Locations on setting.LocationId equals location.Id
                    where setting.Enabled && setting.ImportSessions && location.IsActive
                    select setting.LocationId)
                .TagWith("Locations where booked sessions come in, for the menu and the Sessions page")
                .TagWithCallSite()
                .ToListAsync();

            locations.RemoveAll(x => !SchedulingAccess.CanManageLocation(scope, x));

            if (locations.Count > 0)
            {
                HashSet<int> partiesOn = await CompanyFeatureQueries.GetEnabledLocationIdsAsync(ctx, CompanyFeature.Parties);
                locations.RemoveAll(x => !partiesOn.Contains(x));
            }

            return Result<List<int>>.Ok(locations);
        }
        catch (Exception ex)
        {
            return Result<List<int>>.Fail($"Failed to check where booked sessions are on: {ex.Message}");
        }
    }

    public async Task<Result<BookingImportChoicesView>> SaveChoicesAsync(LocationScope scope, BookingImportChoicesInput input, string actingUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, input.LocationId))
            {
                return Result<BookingImportChoicesView>.Fail(NoAccess);
            }

            foreach (BookingImportTypeInput type in input.Types)
            {
                if (PartyStaffingRule.Normalise(type.PartyType) is not string name || name.Length > BookingImportPartyType.PartyTypeMaxLength)
                {
                    return Result<BookingImportChoicesView>.Fail($"A party type needs a name of up to {BookingImportPartyType.PartyTypeMaxLength} characters.");
                }

                if (type.HireKind is PrivateHireKind kind && !System.Enum.IsDefined(kind))
                {
                    return Result<BookingImportChoicesView>.Fail("Choose what each party type counts as.");
                }
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // The company filter means a location in another company simply isn't found.
            Location? location = await ctx.Locations.AsNoTracking().TagWith("Location whose import choices are being saved (company filter hides other companies)").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == input.LocationId);
            if (location is null)
            {
                return Result<BookingImportChoicesView>.Fail("That location wasn't found.");
            }

            DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
            BookingImportSettings? settings = await ctx.BookingImportSettings
                .TagWith("Import settings for the location, to save what to bring in")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == input.LocationId);

            if (settings is null)
            {
                settings = new BookingImportSettings { CompanyId = location.CompanyId, LocationId = input.LocationId, Id = Guid.NewGuid() };
                ctx.BookingImportSettings.Add(settings);
            }

            (settings.ImportHires, settings.ImportFood, settings.ImportRequests, settings.ImportEmail, settings.ImportSessions) =
                (input.Hires, input.Food, input.Requests, input.Email, input.Sessions);
            settings.UpdateDate = now;
            settings.UpdatedByUserId = actingUserId;

            Dictionary<string, BookingImportPartyType> saved = await LoadTypesAsync(ctx, input.LocationId, CancellationToken.None);

            foreach (BookingImportTypeInput type in input.Types)
            {
                string name = PartyStaffingRule.Normalise(type.PartyType)!;

                if (!saved.TryGetValue(name, out BookingImportPartyType? row))
                {
                    if (type.HireKind is null)
                    {
                        continue;
                    }

                    row = new BookingImportPartyType { Id = Guid.NewGuid(), CompanyId = location.CompanyId, LocationId = input.LocationId, PartyType = name };
                    ctx.BookingImportPartyTypes.Add(row);
                    saved[name] = row;
                }

                if (row.HireKind != type.HireKind)
                {
                    (row.HireKind, row.UpdateDate, row.UpdatedByUserId) = (type.HireKind, now, actingUserId);
                }
            }

            if (!input.Requests)
            {
                await DeleteRequestsAsync(ctx, input.LocationId, CancellationToken.None);
            }

            if (!input.Sessions)
            {
                await BookedSessionImport.HideUpcomingAsync(ctx, input.LocationId, now, CancellationToken.None);
            }

            await ctx.SaveChangesAsync();

            return Result<BookingImportChoicesView>.Ok(await LoadChoicesAsync(ctx, input.LocationId));
        }
        catch (Exception ex)
        {
            return Result<BookingImportChoicesView>.Fail($"Failed to save what to bring in: {ex.Message}");
        }
    }

    private static async Task DeleteRequestsAsync(ApplicationDbContext ctx, int locationId, CancellationToken ct) =>
        (await ctx.PartyBookingRequests
            .TagWith("Typed requests at a location, to delete because they're switched off")
            .TagWithCallSite()
            .Where(x => x.Text != null && x.PartyBooking!.LocationId == locationId)
            .ToListAsync(ct))
        .ForEach(x => x.SetText(null));

    private async Task<BookingImportChoicesView> LoadChoicesAsync(ApplicationDbContext ctx, int locationId)
    {
        BookingImportSettings? settings = await ctx.BookingImportSettings
            .AsNoTracking()
            .TagWith("What a location brings in with its parties")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.LocationId == locationId);

        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        var upcoming = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Party types of a location's upcoming imported parties, for choosing what each counts as")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == Source && x.Status == PartyBookingStatus.Booked && x.StartUtc >= now && x.PartyType != string.Empty)
            .GroupBy(x => x.PartyType)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .ToListAsync();

        Dictionary<string, BookingImportPartyType> saved = await LoadTypesAsync(ctx, locationId, CancellationToken.None);

        // "Play Party" and "play party " are one type.
        List<BookingImportTypeView> types = [.. upcoming
            .Where(x => PartyStaffingRule.Normalise(x.Type) is not null)
            .GroupBy(x => PartyStaffingRule.Normalise(x.Type)!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BookingImportTypeView(g.Key, saved.GetValueOrDefault(g.Key)?.HireKind, g.Sum(x => x.Count)))];

        types.AddRange(saved.Values
            .Where(x => x.HireKind is not null && !types.Any(t => string.Equals(t.PartyType, x.PartyType, StringComparison.OrdinalIgnoreCase)))
            .Select(x => new BookingImportTypeView(x.PartyType, x.HireKind, 0)));

        int sessionBookings = await ctx.BookedSessions
            .AsNoTracking()
            .TagWith("How many bookings a location's upcoming sessions have, beside the switch for them")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive && x.StartUtc >= now)
            .SumAsync(x => x.Bookings);

        return new BookingImportChoicesView(locationId, settings?.ImportHires ?? false, settings?.ImportFood ?? false,
            settings?.ImportRequests ?? false, settings?.ImportEmail ?? false, settings?.ImportSessions ?? false, sessionBookings,
            [.. types.OrderByDescending(x => x.Upcoming).ThenBy(x => x.PartyType, StringComparer.OrdinalIgnoreCase)]);
    }

    private static async Task<Dictionary<string, BookingImportPartyType>> LoadTypesAsync(ApplicationDbContext ctx, int locationId, CancellationToken ct) =>
        (await ctx.BookingImportPartyTypes
            .TagWith("What each imported party type counts as at a location")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId)
            .ToListAsync(ct))
        .ToDictionary(x => x.PartyType, StringComparer.OrdinalIgnoreCase);

    public async Task<Result<bool>> TestConnectionAsync(LocationScope scope, int locationId, string username, string? password)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<bool>.Fail(NoAccess);
            }

            string user = username?.Trim() ?? string.Empty;
            string? pass = string.IsNullOrWhiteSpace(password) ? null : password.Trim();

            if (pass is null)
            {
                await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
                BookingImportSettings? settings = await ctx.BookingImportSettings
                    .AsNoTracking()
                    .TagWith("Saved import settings for the location, for the connection test")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.LocationId == locationId);

                if (settings is null || !settings.HasPassword)
                {
                    return Result<bool>.Fail("Enter a password to test, or save one first.");
                }

                pass = TryUnprotect(settings.PasswordProtected);
                if (user.Length == 0)
                {
                    user = settings.Username;
                }
            }

            if (user.Length == 0 || string.IsNullOrEmpty(pass))
            {
                return Result<bool>.Fail("Enter the Just Step Online email and password to test.");
            }

            return await _client.TestLoginAsync(user, pass, CancellationToken.None);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Couldn't test the connection: {ex.Message}");
        }
    }

    public async Task<Result<BookingImportRunView>> RunNowAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<BookingImportRunView>.Fail(NoAccess);
            }

            int companyId;
            await using (ApplicationDbContext ctx = await _factory.CreateDbContextAsync())
            {
                Location? location = await ctx.Locations.AsNoTracking().TagWith("Location lookup for a manual import run (company filter applies)").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == locationId);
                if (location is null)
                {
                    return Result<BookingImportRunView>.Fail("That location wasn't found.");
                }

                companyId = location.CompanyId;
            }

            BookingImportRunView run = await RunImportAsync(companyId, locationId, BookingImportTrigger.Manual);
            return Result<BookingImportRunView>.Ok(run);
        }
        catch (Exception ex)
        {
            return Result<BookingImportRunView>.Fail($"Couldn't run the import: {ex.Message}");
        }
    }

    public async Task<Result<List<BookingImportRunView>>> GetHistoryAsync(LocationScope scope, int locationId, int take = 20)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<BookingImportRunView>>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<BookingImportRun> runs = await ctx.BookingImportRuns
                .AsNoTracking()
                .TagWith("Recent booking import runs for a location, newest first")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId)
                .OrderByDescending(x => x.StartedAtUtc)
                .Take(Math.Clamp(take, 1, 200))
                .ToListAsync();

            return Result<List<BookingImportRunView>>.Ok([.. runs.Select(ToView)]);
        }
        catch (Exception ex)
        {
            return Result<List<BookingImportRunView>>.Fail($"Failed to load import history: {ex.Message}");
        }
    }

    public async Task<BookingImportRunView> RunImportAsync(int companyId, int locationId, BookingImportTrigger trigger, CancellationToken cancellationToken = default)
    {
        DateTime startedAt = _timeProvider.GetUtcNow().UtcDateTime;

        BookingImportRun run = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            LocationId = locationId,
            StartedAtUtc = startedAt,
            Trigger = trigger,
            Status = BookingImportRunStatus.Failed
        };

        try
        {
            await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync(cancellationToken);

            // Bookings land in Parties, so nothing is fetched or written for a location without it, even
            // when the import was set up before Parties was switched off there.
            if (!await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, locationId, CompanyFeature.Parties, cancellationToken))
            {
                run.Status = BookingImportRunStatus.Skipped;
                run.Error = "Parties is switched off at this location.";
                await ResolveAlertAsync(companyId, locationId, cancellationToken);
                await ResolveAlertAsync(companyId, locationId, cancellationToken, SessionsDedupKey(locationId));
                return await SaveRunAsync(ctx, run, cancellationToken);
            }

            BookingImportSettings? settings = await ctx.BookingImportSettings
                .AsNoTracking()
                .TagWith("Import settings for the location at the start of an import run")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == locationId, cancellationToken);

            if (settings is null || !settings.Enabled || !settings.HasPassword || string.IsNullOrWhiteSpace(settings.Username))
            {
                run.Status = BookingImportRunStatus.Skipped;
                run.Error = "Import is off or has no credentials for this location.";
                await ResolveAlertAsync(companyId, locationId, cancellationToken);
                await ResolveAlertAsync(companyId, locationId, cancellationToken, SessionsDedupKey(locationId));
                return await SaveRunAsync(ctx, run, cancellationToken);
            }

            string password = TryUnprotect(settings.PasswordProtected);
            if (string.IsNullOrEmpty(password))
            {
                run.Status = BookingImportRunStatus.Failed;
                run.Error = PasswordUnreadable;
                _logger.LogWarning("Booking import for location {LocationId} couldn't read its stored password", locationId);
                await RaiseAlertAsync(companyId, locationId, run.Error, cancellationToken);
                return await SaveRunAsync(ctx, run, cancellationToken);
            }

            JustStepVisit visit = new(settings.Username, password);
            await ImportPartiesAsync(settings, visit, run, cancellationToken);

            // Not after a sign-in that failed: trying again at once could lock the account.
            if (settings.ImportSessions && (visit.SignedIn || run.Status is not (BookingImportRunStatus.Failed or BookingImportRunStatus.LoginFailed)))
            {
                await ImportSessionsAsync(visit, run, cancellationToken);
            }
            else if (!settings.ImportSessions)
            {
                // Somebody can switch them off while a run is saving them, so this hides any left over.
                await BookedSessionImport.HideUpcomingAsync(ctx, locationId, startedAt, cancellationToken);
                await ctx.SaveChangesAsync(cancellationToken);
                await ResolveAlertAsync(companyId, locationId, cancellationToken, SessionsDedupKey(locationId));
            }

            await using ApplicationDbContext runs = await _systemFactory.CreateDbContextAsync(cancellationToken);
            return await SaveRunAsync(runs, run, cancellationToken);
        }
        catch (Exception ex)
        {
            await FailPartiesAsync(run, ex, cancellationToken);

            try
            {
                await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync(cancellationToken);
                return await SaveRunAsync(ctx, run, cancellationToken);
            }
            catch (Exception saveEx)
            {
                _logger.LogError(saveEx, "Couldn't record the failed booking import run for location {LocationId}", locationId);
                return ToView(run);
            }
        }
    }

    // Reads and saves the parties, and sets how the run went. Trouble here is recorded rather than thrown,
    // so it doesn't stop the sessions.
    private async Task ImportPartiesAsync(BookingImportSettings settings, JustStepVisit visit, BookingImportRun run, CancellationToken cancellationToken)
    {
        (int companyId, int locationId) = (run.CompanyId, run.LocationId);

        try
        {
            DateOnly today = RotaTime.Today(run.StartedAtUtc);
            DateOnly from = today.AddDays(-WindowBackDays);
            DateOnly to = today.AddDays(WindowForwardDays);
            Result<IReadOnlyList<ExternalBookingDto>> fetch = await _client.FetchBookingsAsync(visit, from, to, settings.ImportEmail, cancellationToken);

            if (!fetch.IsSuccess)
            {
                _logger.LogWarning("Just Step booking import failed for location {LocationId}: {Error}", locationId, fetch.Error);
                bool badLogin = string.Equals(fetch.Error, JustStepClient.RejectedSignInMessage, StringComparison.Ordinal);
                run.Status = badLogin ? BookingImportRunStatus.LoginFailed : BookingImportRunStatus.Failed;
                run.Error = Truncate(fetch.Error);
                await RaiseAlertAsync(companyId, locationId, fetch.Error, cancellationToken);
                return;
            }

            HashSet<DateOnly> touchedDays = await PartySaves.RetryAsync(async () =>
            {
                try
                {
                    await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync(cancellationToken);

                    return await ApplyBookingsAsync(ctx, settings, fetch.Data!, from, to, run.StartedAtUtc, run, cancellationToken);
                }
                catch
                {
                    // Nothing from this try was saved.
                    (run.Imported, run.Updated, run.Failed, run.Error) = (0, 0, 0, null);
                    throw;
                }
            }, cancellationToken);

            _partySchedule?.Invalidate(locationId);

            if (_staffingWatch is not null && touchedDays.Count > 0)
            {
                // One check for the whole run; the watch ignores days outside its horizon and sends
                // at most one notification, however many days this run changed.
                await _staffingWatch.CheckDaysAsync(locationId, touchedDays, null, cancellationToken);
            }

            bool anyChanges = run.Imported + run.Updated > 0;
            run.Status = run.Failed > 0
                ? BookingImportRunStatus.PartialSuccess
                : anyChanges ? BookingImportRunStatus.Success : BookingImportRunStatus.NoChanges;

            // Set when too many parties were missing to cancel them.
            if (run.Error is string problem)
            {
                run.Status = BookingImportRunStatus.PartialSuccess;
                await RaiseAlertAsync(companyId, locationId, problem, cancellationToken);
            }
            else
            {
                await ResolveAlertAsync(companyId, locationId, cancellationToken);
            }

            await ReadBookedDatesAsync(visit, locationId, [.. fetch.Data!.Select(x => x.Ref)], today, run.StartedAtUtc, cancellationToken);
        }
        catch (Exception ex)
        {
            await FailPartiesAsync(run, ex, cancellationToken);
        }
    }

    // The parties are in without these, so trouble here is only logged, and the next run tries again.
    private async Task ReadBookedDatesAsync(JustStepVisit visit, int locationId, IReadOnlyCollection<string> refs, DateOnly today, DateTime now, CancellationToken ct)
    {
        try
        {
            await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync(ct);

            foreach ((DateOnly from, DateOnly to) in await PartyBookedDates.DaysToReadAsync(ctx, locationId, refs, today, WindowBackDays, now, ct))
            {
                Result<IReadOnlyDictionary<string, DateTime>> fetch = await _client.FetchBookedDatesAsync(visit, from, to, ct);

                if (fetch.Data is not { } booked)
                {
                    _logger.LogWarning("Couldn't read when parties from {From} to {To} were booked for location {LocationId}: {Error}", from, to, locationId, fetch.Error);
                    continue;
                }

                await PartySaves.RetryAsync(async () =>
                {
                    await using ApplicationDbContext saving = await _systemFactory.CreateDbContextAsync(ct);
                    await PartyBookedDates.SaveAsync(saving, locationId, from, to, booked, now, ct);

                    return true;
                }, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server is stopping. The parties are saved, so that isn't a failed import.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't save when parties were booked for location {LocationId}", locationId);
        }
    }

    private async Task FailPartiesAsync(BookingImportRun run, Exception ex, CancellationToken ct)
    {
        _logger.LogError(ex, "Booking import failed for location {LocationId}", run.LocationId);
        run.Status = BookingImportRunStatus.Failed;
        run.Error = Truncate($"The import hit an error: {ex.Message}");
        await RaiseAlertAsync(run.CompanyId, run.LocationId, run.Error, ct);
    }

    // Counts who is booked into sessions, for the same days as the parties. Recorded and alerted on its own.
    private async Task ImportSessionsAsync(JustStepVisit visit, BookingImportRun run, CancellationToken ct)
    {
        DateOnly today = RotaTime.Today(run.StartedAtUtc);
        IReadOnlyList<DateOnly> placesDays = [];

        try
        {
            await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync(ct);
            placesDays = await BookedSessionImport.PlacesDaysAsync(ctx, run.LocationId, today, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Couldn't choose which days to read session places for at location {LocationId}", run.LocationId);
        }

        SessionsRead read = await CountSessionsAsync(visit, run, today.AddDays(-WindowBackDays), today.AddDays(WindowForwardDays), placesDays, ct);

        // Nothing was counted, so how the run went is down to the parties.
        if (read == SessionsRead.SwitchedOff)
        {
            await ResolveAlertAsync(run.CompanyId, run.LocationId, ct, SessionsDedupKey(run.LocationId));
            return;
        }

        run.Status = run.Status switch
        {
            BookingImportRunStatus.Success or BookingImportRunStatus.NoChanges when run.SessionsError is not null => BookingImportRunStatus.PartialSuccess,
            BookingImportRunStatus.NoChanges when run.SessionsChanged > 0 => BookingImportRunStatus.Success,

            // The parties went wrong and the sessions didn't.
            BookingImportRunStatus.Failed when read != SessionsRead.Failed => BookingImportRunStatus.PartialSuccess,
            _ => run.Status
        };

        if (read is SessionsRead.Failed or SessionsRead.NeedsLook)
        {
            await RaiseAlertAsync(run.CompanyId, run.LocationId, run.SessionsError, ct, SessionsDedupKey(run.LocationId), "Booked sessions import failed");
            return;
        }

        await ResolveAlertAsync(run.CompanyId, run.LocationId, ct, SessionsDedupKey(run.LocationId));
    }

    private enum SessionsRead { Done, NeedsLook, Failed, SwitchedOff }

    // Reads and saves the sessions between two days, and adds to the run's counts. When it fails, the reason
    // is on the run.
    private async Task<SessionsRead> CountSessionsAsync(JustStepVisit visit, BookingImportRun run, DateOnly from, DateOnly to, IReadOnlyList<DateOnly> placesDays, CancellationToken ct)
    {
        try
        {
            Result<ExternalSessionsDto> fetch = await _client.FetchSessionsAsync(visit, from, to, placesDays, ct);

            if (fetch.Data is not ExternalSessionsDto sessions)
            {
                run.SessionsError = Truncate(fetch.Error);
                _logger.LogWarning("Just Step session import failed for location {LocationId}: {Error}", run.LocationId, fetch.Error);
                return SessionsRead.Failed;
            }

            await using ApplicationDbContext ctx = await _systemFactory.CreateDbContextAsync(ct);

            // Reading can take a while, so go by what's switched on now and not when the run began.
            if (!await StillOnAsync(ctx, run.LocationId, ct))
            {
                return SessionsRead.SwitchedOff;
            }

            BookedSessionImport.Outcome outcome = await BookedSessionImport.ApplyAsync(ctx, run.CompanyId, run.LocationId, sessions, from, to, run.StartedAtUtc, ct);
            run.SessionsSeen += outcome.Seen;
            run.SessionsChanged += outcome.Changed;
            run.SessionsError ??= Truncate(outcome.Problem);

            // Switching off hides what was there at the time, which may have been just before these were saved.
            if (!await StillOnAsync(ctx, run.LocationId, ct))
            {
                await BookedSessionImport.HideUpcomingAsync(ctx, run.LocationId, run.StartedAtUtc, ct);
                await ctx.SaveChangesAsync(ct);
                return SessionsRead.SwitchedOff;
            }

            return outcome.NeedsLook ? SessionsRead.NeedsLook : SessionsRead.Done;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Session import failed for location {LocationId}", run.LocationId);
            run.SessionsError = Truncate($"The import hit an error: {ex.Message}");
            return SessionsRead.Failed;
        }
    }

    private static Task<bool> StillOnAsync(ApplicationDbContext ctx, int locationId, CancellationToken ct) =>
        ctx.BookingImportSettings
            .AsNoTracking()
            .TagWith("Whether the import and booked sessions are still switched on, around saving sessions")
            .TagWithCallSite()
            .AnyAsync(x => x.LocationId == locationId && x.Enabled && x.ImportSessions, ct);

    public async Task<Result<BookingImportRunView>> BringInPastSessionsAsync(LocationScope scope, int locationId, DateOnly from)
    {
        if (!SchedulingAccess.CanManageLocation(scope, locationId))
        {
            return Result<BookingImportRunView>.Fail(NoAccess);
        }

        if (!_bringingInPast.TryAdd(locationId, true))
        {
            return Result<BookingImportRunView>.Fail("Past sessions are already being brought in for this location.");
        }

        try
        {
            DateTime startedAt = _timeProvider.GetUtcNow().UtcDateTime;

            // The ordinary import looks after the days since.
            DateOnly last = RotaTime.Today(startedAt).AddDays(-WindowBackDays - 1);

            if (from < FirstPastDay || from > last)
            {
                return Result<BookingImportRunView>.Fail($"Pick a day from {FirstPastDay:d MMMM yyyy} to {last:d MMMM yyyy}.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // The company filter means a location in another company simply isn't found.
            BookingImportSettings? settings = await ctx.BookingImportSettings
                .AsNoTracking()
                .TagWith("Import settings for the location, to bring in past sessions (company filter applies)")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == locationId);

            if (settings is null || !settings.Enabled || !settings.ImportSessions || !settings.HasPassword || string.IsNullOrWhiteSpace(settings.Username)
                || !await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, locationId, CompanyFeature.Parties))
            {
                return Result<BookingImportRunView>.Fail("Switch on the import and booked sessions for this location first.");
            }

            string password = TryUnprotect(settings.PasswordProtected);
            if (string.IsNullOrEmpty(password))
            {
                return Result<BookingImportRunView>.Fail(PasswordUnreadable);
            }

            BookingImportRun run = new()
            {
                Id = Guid.NewGuid(),
                CompanyId = settings.CompanyId,
                LocationId = locationId,
                StartedAtUtc = startedAt,
                Trigger = BookingImportTrigger.PastSessions
            };

            JustStepVisit visit = new(settings.Username, password);
            SessionsRead read = SessionsRead.Done;

            // Newest first, so if it stops partway the days people look at most are in.
            for (DateOnly month = new(last.Year, last.Month, 1); read is SessionsRead.Done or SessionsRead.NeedsLook && month.AddMonths(1) > from; month = month.AddMonths(-1))
            {
                if (month.Month != last.Month || month.Year != last.Year)
                {
                    await Task.Delay(PastPause, _timeProvider);
                }

                DateOnly monthEnd = month.AddMonths(1).AddDays(-1);
                read = await CountSessionsAsync(visit, run, month < from ? from : month, monthEnd > last ? last : monthEnd, [], CancellationToken.None);
            }

            if (read == SessionsRead.SwitchedOff)
            {
                run.SessionsError = "Booked sessions were switched off before all of the past ones were in.";
            }

            // Reading everything but a booking or two isn't a failure, even when nothing had changed.
            run.Status = run.SessionsError is null
                ? run.SessionsChanged > 0 ? BookingImportRunStatus.Success : BookingImportRunStatus.NoChanges
                : run.SessionsChanged > 0 || read != SessionsRead.Failed ? BookingImportRunStatus.PartialSuccess
                : run.SessionsError == JustStepClient.RejectedSignInMessage ? BookingImportRunStatus.LoginFailed : BookingImportRunStatus.Failed;

            return Result<BookingImportRunView>.Ok(await SaveRunAsync(ctx, run, CancellationToken.None));
        }
        catch (Exception ex)
        {
            return Result<BookingImportRunView>.Fail($"Couldn't bring in past sessions: {ex.Message}");
        }
        finally
        {
            _bringingInPast.TryRemove(locationId, out _);
        }
    }

    // Upserts each report row into PartyBookings, keyed on (location, source, ref). New rows are
    // created as booked; an existing row is only written (and counted as Updated) when a mapped
    // field actually changed, so an unchanged run is a true no-op. A booking that has dropped out of
    // Just Step within the imported window is cancelled, so cancellations there flow through too.
    // A booking's Lanyard status is otherwise left alone, so a local cancellation sticks.
    // Returns the venue-local days whose parties changed in a way that can change their staffing: a
    // new booking, a new time or type (both the old and the new day), or a cancellation.
    private async Task<HashSet<DateOnly>> ApplyBookingsAsync(ApplicationDbContext ctx, BookingImportSettings settings,
        IReadOnlyList<ExternalBookingDto> bookings, DateOnly from, DateOnly to, DateTime now, BookingImportRun run, CancellationToken ct)
    {
        (int companyId, int locationId) = (run.CompanyId, run.LocationId);
        run.BookingsSeen = bookings.Count;
        HashSet<DateOnly> touchedDays = [];
        HashSet<DateOnly> resizedDays = [];

        // Reading the report can take most of a minute, so go by what's switched on now and not when the run began.
        settings = await ctx.BookingImportSettings
            .AsNoTracking()
            .TagWith("What to bring in, read again once Just Step has answered")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.LocationId == locationId, ct) ?? settings;

        // Somebody can still switch requests off while a run is saving them, so the next run deletes any left over.
        if (!settings.ImportRequests)
        {
            await DeleteRequestsAsync(ctx, locationId, ct);
        }

        // Just Step can list the same reference more than once in a window; keep the last and count
        // each ref once, so the run's totals are honest and we never insert the same booking twice.
        List<ExternalBookingDto> unique = [.. bookings
            .GroupBy(x => x.Ref)
            .Select(g => g.Last())];

        List<string> refs = [.. unique.Select(x => x.Ref)];

        Dictionary<string, PartyBooking> existing = await ctx.PartyBookings
            .TagWith("Existing bookings from this source matching the scraped refs, to update not duplicate")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == Source && x.ExternalRef != null && refs.Contains(x.ExternalRef))
            .ToDictionaryAsync(x => x.ExternalRef!, ct);

        List<Guid> existingIds = [.. existing.Values.Select(x => x.Id)];
        List<PartyParentLink> confirmedLinks = await ctx.PartyParentLinks
            .TagWith("Parents who have confirmed numbers for these parties, so an import doesn't put the booked number back")
            .TagWithCallSite()
            .Where(x => x.ConfirmedUtc != null && existingIds.Contains(x.PartyBookingId))
            .ToListAsync(ct);

        // Turning a link off keeps the answers, so the working link counts, or else the last one there was.
        Dictionary<Guid, PartyParentLink> confirmed = confirmedLinks
            .GroupBy(x => x.PartyBookingId)
            .ToDictionary(x => x.Key, x => x.OrderByDescending(l => l.IsActive).ThenByDescending(l => l.TurnedOffUtc).First());

        Dictionary<string, BookingImportPartyType> types = settings.ImportHires ? await LoadTypesAsync(ctx, locationId, ct) : [];
        Dictionary<Guid, PartyBookingRequest> requests = settings.ImportRequests ? await LoadRequestsAsync(ctx, existingIds, ct) : [];

        foreach (ExternalBookingDto dto in unique)
        {
            try
            {
                TimeOnly startTime = dto.StartTime ?? DefaultStart;
                DateTime startUtc = RotaTime.ToUtc(dto.PartyDate, startTime);
                TimeOnly endTime = dto.EndTime ?? startTime.Add(DefaultLength);
                DateTime endUtc = RotaTime.ToUtc(dto.PartyDate, endTime);
                if (endUtc <= startUtc)
                {
                    endUtc = startUtc.Add(DefaultLength);
                }

                bool isNew = !existing.TryGetValue(dto.Ref, out PartyBooking? booking);

                if (isNew)
                {
                    booking = new PartyBooking
                    {
                        Id = Guid.NewGuid(),
                        CompanyId = companyId,
                        LocationId = locationId,
                        Status = PartyBookingStatus.Booked,
                        CreateDate = now,
                        CreateByUserId = ImportUserId,
                        ExternalSource = Source,
                        ExternalRef = dto.Ref
                    };
                    ctx.PartyBookings.Add(booking);
                    existing[dto.Ref] = booking;
                }

                // Assign the mapped fields. For an existing row EF only marks it Modified when a value
                // actually differs, so an identical booking produces no write. PaymentNotes is built
                // without the run time, so re-importing the same figures doesn't look like a change.
                booking!.StartUtc = startUtc;
                booking.EndUtc = endUtc;
                booking.PartyType = dto.PartyType;

                if (settings.ImportHires)
                {
                    ApplyHireKind(booking, types.GetValueOrDefault(PartyStaffingRule.Normalise(dto.PartyType) ?? string.Empty)?.HireKind);
                }

                // A hire has no birthday child, eating time or laser tag time. Allergies typed here are left for a person to clear.
                booking.ChildName = booking.IsPrivateHire ? string.Empty : dto.ChildName;
                booking.ChildAgeTurning = booking.IsPrivateHire ? null : AgeTurning(dto.PartyDate, dto.ChildDob);

                if (booking.IsPrivateHire)
                {
                    (booking.EatTimeUtc, booking.LaserTagTimeUtc) = (null, null);
                }

                if (settings.ImportFood && !booking.IsPrivateHire)
                {
                    ApplyFood(booking, dto.Food ?? ImportedPartyFood.None, isNew);
                }

                if (settings.ImportEmail && string.IsNullOrWhiteSpace(booking.ContactEmail))
                {
                    booking.ContactEmail = dto.ContactEmail;
                }

                booking.ContactName = dto.ContactName;
                booking.ContactPhone = dto.ContactPhone;
                // The parent's confirmed number stays until the number in Just Step changes.
                if (!confirmed.TryGetValue(booking.Id, out PartyParentLink? link) || link.BookedChildren != dto.Quantity)
                {
                    booking.ExpectedChildren = dto.Quantity;

                    if (link is not null)
                    {
                        link.BookedChildren = dto.Quantity;
                    }
                }

                booking.TotalPrice = dto.TotalDue;
                booking.PaymentNotes = PaymentNote(dto);
                booking.ExternalIsProvisional = dto.IsProvisional;
                bool requestChanged = settings.ImportRequests && ApplyRequest(ctx, booking, dto.Request, requests, now);

                if (isNew)
                {
                    booking.ExternalLastImportedUtc = now;
                    run.Imported++;
                    touchedDays.Add(RotaTime.LocalDate(booking.StartUtc));
                }
                else if (ctx.Entry(booking).State == EntityState.Modified)
                {
                    if (AffectsStaffing(ctx.Entry(booking)))
                    {
                        touchedDays.Add(RotaTime.LocalDate(ctx.Entry(booking).Property(x => x.StartUtc).OriginalValue));
                        touchedDays.Add(RotaTime.LocalDate(booking.StartUtc));
                    }

                    // More children may need a bigger room, though not more staff.
                    if (ctx.Entry(booking).Property(x => x.ExpectedChildren).IsModified)
                    {
                        resizedDays.Add(RotaTime.LocalDate(booking.StartUtc));
                    }

                    booking.UpdateDate = _timeProvider.GetUtcNow().UtcDateTime;
                    booking.UpdateByUserId = ImportUserId;
                    booking.ExternalLastImportedUtc = now;
                    run.Updated++;
                }
                else if (requestChanged)
                {
                    run.Updated++;
                }
                // Otherwise unchanged: leave the row untouched (no write, not counted).
            }
            catch (Exception ex)
            {
                run.Failed++;
                _logger.LogWarning("Couldn't map Just Step booking {Ref} for location {LocationId}: {Error}", dto.Ref, locationId, ex.Message);
            }
        }

        List<PartyBooking> cancelled = await CancelDroppedBookingsAsync(ctx, run, refs, from, to, now, ct);
        run.Updated += cancelled.Count;
        touchedDays.UnionWith(cancelled.Select(x => RotaTime.LocalDate(x.StartUtc)));

        // Once everything the run changed is in place, so it sees new, moved and cancelled parties together.
        await (_roomAssigner?.SaveAsync(ctx, [new PartyRoomDays(locationId, [.. touchedDays.Union(resizedDays)])], ct) ?? ctx.SaveChangesAsync(ct));

        return touchedDays;
    }

    // Party staffing goes by when a party is and what type it is; the contact, child, price and
    // guest count don't change who's needed.
    private static bool AffectsStaffing(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<PartyBooking> entry) =>
        entry.Property(x => x.StartUtc).IsModified
        || entry.Property(x => x.EndUtc).IsModified
        || entry.Property(x => x.PartyType).IsModified
        || entry.Property(x => x.HireKind).IsModified;

    // What a person chose stays until Just Step's type counts as something else. A hire marked by hand
    // before the import first looked at it counts as chosen.
    private static void ApplyHireKind(PartyBooking booking, PrivateHireKind? kind)
    {
        if (booking.ExternalHireKind == kind)
        {
            return;
        }

        if (booking.ExternalHireKind is not null || booking.HireKind is null)
        {
            booking.HireKind = kind;
        }

        booking.ExternalHireKind = kind;
    }

    // The same for the food. Every party starts on Hot, so before the first look only Cold was chosen.
    private static void ApplyFood(PartyBooking booking, ImportedPartyFood food, bool isNew)
    {
        if (booking.ExternalFood == food)
        {
            return;
        }

        bool chosenHere = !isNew && booking.ExternalFood is null && booking.MenuType == PartyMenuType.Cold;

        if (!chosenHere && food is ImportedPartyFood.Hot or ImportedPartyFood.Cold)
        {
            booking.MenuType = food == ImportedPartyFood.Cold ? PartyMenuType.Cold : PartyMenuType.Hot;
        }

        booking.ExternalFood = food;
    }

    // Only a party that is still booked and finished less than 30 days ago has its request kept, so one
    // that has been deleted never comes back.
    private static bool ApplyRequest(ApplicationDbContext ctx, PartyBooking booking, string? text, Dictionary<Guid, PartyBookingRequest> requests, DateTime now)
    {
        if (booking.Status != PartyBookingStatus.Booked || booking.EndUtc < now.AddDays(-PartyPageRules.AllergyRetentionDays))
        {
            text = null;
        }

        if (!requests.TryGetValue(booking.Id, out PartyBookingRequest? request))
        {
            if (text is null)
            {
                return false;
            }

            request = new PartyBookingRequest { PartyBookingId = booking.Id, CompanyId = booking.CompanyId };
            ctx.PartyBookingRequests.Add(request);
            requests[booking.Id] = request;
        }

        return request.SetText(text);
    }

    private static async Task<Dictionary<Guid, PartyBookingRequest>> LoadRequestsAsync(ApplicationDbContext ctx, List<Guid> bookingIds, CancellationToken ct) =>
        await ctx.PartyBookingRequests
            .TagWith("Typed requests of these parties, to change or delete")
            .TagWithCallSite()
            .Where(x => bookingIds.Contains(x.PartyBookingId))
            .ToDictionaryAsync(x => x.PartyBookingId, ct);

    // Cancels still-booked imported parties inside the fetched window whose reference didn't come
    // back this time - they've been cancelled or removed in Just Step. Skips the whole step when the
    // report came back empty, so a one-off empty response can't wipe a window of bookings, or when so
    // many upcoming parties are missing that the report is likely wrong. run.Error then says so.
    private async Task<List<PartyBooking>> CancelDroppedBookingsAsync(ApplicationDbContext ctx, BookingImportRun run, List<string> seenRefs,
        DateOnly from, DateOnly to, DateTime now, CancellationToken ct)
    {
        int locationId = run.LocationId;
        DateTime windowFromUtc = RotaTime.StartOfDayUtc(from);
        DateTime windowToUtc = RotaTime.StartOfDayUtc(to.AddDays(1));

        List<PartyBooking> dropped = await ctx.PartyBookings
            .TagWith("Bookings from this source in the window that the latest scrape no longer lists")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId
                && x.ExternalSource == Source
                && x.Status == PartyBookingStatus.Booked
                && x.StartUtc >= windowFromUtc && x.StartUtc < windowToUtc
                && (x.ExternalRef == null || !seenRefs.Contains(x.ExternalRef)))
            .ToListAsync(ct);

        int missing = dropped.Count(x => x.StartUtc >= now);

        if (missing >= TooManyMissing)
        {
            int upcoming = await ctx.PartyBookings
                .TagWith("How many imported parties are still to come, to judge whether too many are missing from the report")
                .TagWithCallSite()
                .CountAsync(x => x.LocationId == locationId && x.ExternalSource == Source && x.Status == PartyBookingStatus.Booked
                    && x.StartUtc >= now && x.StartUtc < windowToUtc, ct);

            if (IsTooManyMissing(missing, upcoming))
            {
                run.Error = $"{missing} of {upcoming} upcoming parties are missing from Just Step Online's report, so none were cancelled. "
                    + "Check them in Just Step Online. If any are off, cancel them in Lanyard.";
                _logger.LogWarning("{Missing} of {Upcoming} upcoming parties are missing from the Just Step report for location {LocationId}; none cancelled", missing, upcoming, locationId);
                return [];
            }
        }

        if (seenRefs.Count == 0 || dropped.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, PartyBookingRequest> requests = await LoadRequestsAsync(ctx, [.. dropped.Select(x => x.Id)], ct);

        foreach (PartyBooking booking in dropped)
        {
            requests.GetValueOrDefault(booking.Id)?.SetText(null);
            booking.Status = PartyBookingStatus.Cancelled;
            booking.UpdateDate = _timeProvider.GetUtcNow().UtcDateTime;
            booking.UpdateByUserId = ImportUserId;
            booking.ExternalLastImportedUtc = now;
        }

        _logger.LogInformation("Cancelled {Count} booking(s) no longer in Just Step for location {LocationId}", dropped.Count, locationId);

        return dropped;
    }

    private static int? AgeTurning(DateOnly partyDate, DateOnly? dob)
    {
        if (dob is null)
        {
            return null;
        }

        int age = partyDate.Year - dob.Value.Year;
        return age is >= 1 and <= 30 ? age : null;
    }

    // No run time in here on purpose: re-importing the same figures must produce the same text, so
    // an unchanged booking isn't rewritten every run.
    private static string? PaymentNote(ExternalBookingDto dto)
    {
        if (dto.Paid is null && dto.Balance is null)
        {
            return null;
        }

        return $"Imported from Just Step: paid £{dto.Paid ?? 0m:0.00}, balance £{dto.Balance ?? 0m:0.00}.";
    }

    private async Task<BookingImportRunView> SaveRunAsync(ApplicationDbContext ctx, BookingImportRun run, CancellationToken ct)
    {
        run.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        ctx.BookingImportRuns.Add(run);
        await ctx.SaveChangesAsync(ct);
        return ToView(run);
    }

    private async Task RaiseAlertAsync(int companyId, int locationId, string? detail, CancellationToken ct, string? key = null, string title = "Booking import failed")
    {
        try
        {
            Result<OperationsAlertRaiseOutcome> result = await _alertWriter.RaiseAsync(new OperationsAlertRaise(
                companyId, locationId, OperationsAlertType.PartyBookingImportFailed, OperationsAlertSeverity.Warning,
                key ?? DedupKey(locationId), title, Truncate(detail), AlertUrl,
                NotifyTopic: NotificationTopic.PartyBookingImportFailed), ct);

            if (!result.IsSuccess)
            {
                _logger.LogWarning("Couldn't raise booking import alert for location {LocationId}: {Error}", locationId, result.Error);
            }
        }
        catch (Exception ex)
        {
            // The alert is a side effect; it must never stop or fail the import.
            _logger.LogWarning(ex, "Error raising booking import alert for location {LocationId}", locationId);
        }
    }

    private async Task ResolveAlertAsync(int companyId, int locationId, CancellationToken ct, string? key = null)
    {
        try
        {
            await _alertWriter.ResolveAsync(companyId, key ?? DedupKey(locationId), "The booking import ran successfully.", ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error clearing booking import alert for location {LocationId}", locationId);
        }
    }

    private string TryUnprotect(string protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue))
        {
            return string.Empty;
        }

        try
        {
            return _protector.Unprotect(protectedValue);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't decrypt a stored booking import password");
            return string.Empty;
        }
    }

    private static string? Truncate(string? value) =>
        value is null ? null : value.Length <= 500 ? value : value[..500];

    private static BookingImportSettingsView ToView(BookingImportSettings? settings, int locationId) =>
        settings is null
            ? new BookingImportSettingsView(locationId, false, string.Empty, false,
                BookingImportSchedule.DefaultFrequencyHours, BookingImportSchedule.DefaultActiveStartHour, BookingImportSchedule.DefaultActiveEndHour, null)
            : new BookingImportSettingsView(locationId, settings.Enabled, settings.Username, settings.HasPassword,
                settings.FrequencyHours, settings.ActiveStartHour, settings.ActiveEndHour, settings.UpdateDate);

    private static BookingImportRunView ToView(BookingImportRun run) =>
        new(run.Id, run.LocationId, run.StartedAtUtc, run.CompletedAtUtc, run.Status, run.Trigger,
            run.BookingsSeen, run.Imported, run.Updated, run.Skipped, run.Failed, run.Error)
        {
            SessionsSeen = run.SessionsSeen,
            SessionsChanged = run.SessionsChanged,
            SessionsError = run.SessionsError
        };
}
