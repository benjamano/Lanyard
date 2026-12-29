using Lanyard.Application.Services.Common;
using Lanyard.Application.Services.LaserGames;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.WhatsOn;
using Lanyard.Infrastructure.Branding;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.LaserArena;

public class ArenaScreenService(
    IDbContextFactory<ApplicationDbContext> factory,
    IGameResultService gameResultService,
    ICompanyLocationService companyLocationService,
    ILocationOpeningHoursService openingHoursService,
    IWhatsOnService whatsOnService,
    ILaserGameStatusStore statusStore,
    ILaserGameShareService shareService,
    ILogger<ArenaScreenService> logger) : IArenaScreenService
{
    // The top three and the five below them.
    private const int HallOfFamePlaces = 8;

    public async Task<Result<ArenaIdleData>> GetIdleDataAsync(int companyId, Guid clientId, HallOfFamePeriod period, bool showParties, string baseUrl, DateTime nowUtc)
    {
        try
        {
            Result<CompanyBrandingInfo> branding = await companyLocationService.GetCompanyBrandingAsync(companyId);
            IReadOnlyList<HallOfFameEntryDTO> scores = Read(await gameResultService.GetTopScoresAsync(period, HallOfFamePlaces, clientId, companyId), "top scores", clientId);
            IReadOnlyList<HallOfFameEntryDTO> accuracy = Read(await gameResultService.GetTopAccuracyAsync(period, HallOfFamePlaces, clientId, companyId), "best accuracy", clientId);
            IReadOnlyList<RecentGameDTO> lastGame = Read(await gameResultService.GetRecentGamesAsync(clientId, 1, companyId), "the last game", clientId);
            int? locationId = await FindLocationAsync(companyId, clientId);

            Result<ArenaSharedGame?> latest = await GetLatestGameAsync(companyId, clientId, baseUrl, nowUtc);

            return Result<ArenaIdleData>.Ok(new ArenaIdleData
            {
                Venue = branding.Data?.Name ?? string.Empty,
                BrandHex = BrandConstants.ResolveAccentColor(branding.Data?.ThemeColorHex),
                Period = Describe(period),
                PlayedToday = lastGame.Any(x => RotaTime.LocalDate(x.EndedAtUtc) == RotaTime.LocalDate(nowUtc)),
                TopScores = [.. scores.Select(x => ToRecord(x, x.Score, nowUtc))],
                BestAccuracy = [.. accuracy.Select(x => ToRecord(x, x.Accuracy, nowUtc))],
                OpeningHours = locationId is int open ? await DescribeOpeningHoursAsync(open, nowUtc) : null,
                Upcoming = showParties && locationId is int parties ? await GetUpcomingAsync(companyId, parties, nowUtc) : [],
                LatestGame = latest.Data,
                LatestGameFailed = !latest.IsSuccess
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the Arena screen's between-games data for client {ClientId}", clientId);

            return Result<ArenaIdleData>.Fail($"Failed to load the Arena screen: {ex.Message}");
        }
    }

    // Only the game this kiosk has just had saved, which the store forgets as soon as another starts,
    // and only on the day it was played.
    private async Task<Result<ArenaSharedGame?>> GetLatestGameAsync(int companyId, Guid clientId, string baseUrl, DateTime nowUtc)
    {
        if (statusStore.GetLastSavedGame(clientId) is not SavedLaserGame saved)
        {
            return Result<ArenaSharedGame?>.Ok(null);
        }

        Result<SharedGameLink?> link = await shareService.GetLinkAsync(saved.GameResultId, companyId);

        if (!link.IsSuccess)
        {
            logger.LogWarning("Arena screen for client {ClientId} is missing {Part}: {Error}", clientId, "the code to scan", link.Error);

            return Result<ArenaSharedGame?>.Fail(link.Error ?? "The game's link couldn't be read.");
        }

        return Result<ArenaSharedGame?>.Ok(link.Data is SharedGameLink game && RotaTime.LocalDate(game.EndedAtUtc) == RotaTime.LocalDate(nowUtc)
            ? new ArenaSharedGame(
                QrCodeDataUri.Create($"{baseUrl.TrimEnd('/')}{LaserGameShareService.PathFor(game.Token)}"),
                (game.StartIsEstimate ? "≈ " : string.Empty) + RotaFormat.LocalTime(game.StartedAtUtc),
                game.EndedAtUtc)
            : null);
    }

    private IReadOnlyList<T> Read<T>(Result<IReadOnlyList<T>> result, string what, Guid clientId)
    {
        if (!result.IsSuccess)
        {
            logger.LogWarning("Arena screen for client {ClientId} is missing {Part}: {Error}", clientId, what, result.Error);
        }

        return result.Data ?? [];
    }

    // The kiosk's own location, or the company's only one. With several and none set on the kiosk
    // there's no telling which venue it's in, so opening hours and parties are left out.
    private async Task<int?> FindLocationAsync(int companyId, Guid clientId)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

        int? kioskLocationId = await ctx.Clients
            .AsNoTracking()
            .TagWith("Which location a laser game kiosk is in, for the Arena screen")
            .TagWithCallSite()
            .Where(x => x.Id == clientId && x.CompanyId == companyId)
            .Select(x => x.LocationId)
            .FirstOrDefaultAsync();

        List<Location> locations = (await companyLocationService.GetLocationsAsync(companyId)).Data ?? [];

        return locations.FirstOrDefault(x => x.Id == kioskLocationId)?.Id
            ?? (locations.Count == 1 ? locations[0].Id : null);
    }

    private async Task<string?> DescribeOpeningHoursAsync(int locationId, DateTime nowUtc)
    {
        DateOnly today = RotaTime.LocalDate(nowUtc);

        if ((await openingHoursService.GetCalendarAsync(locationId, today, today)).Data is not OpeningCalendar opening)
        {
            return null;
        }

        // Without the name of a day marked closed: staff write those for themselves, and this is for customers.
        if (!opening.HasHours && !opening.IsClosedDay(today))
        {
            return null;
        }

        List<string> windows = [.. opening.On(today)
            .Select(x => $"{x.OpensAt.ToString("HH:mm", RotaFormat.Uk)} to {x.ClosesAt.ToString("HH:mm", RotaFormat.Uk)}")];

        return windows.Count == 0 ? "Closed today" : $"Open today {string.Join(" and ", windows)}";
    }

    private async Task<IReadOnlyList<ArenaUpcoming>> GetUpcomingAsync(int companyId, int locationId, DateTime nowUtc)
    {
        Result<WhatsOnDay> day = await whatsOnService.GetDashboardDayAsync(viewer: null, companyId, locationId, RotaTime.LocalDate(nowUtc));

        return [.. (day.Data?.Items ?? [])
            .Where(x => !x.IsCancelled && !x.IsProvisional && x.StartUtc > nowUtc)
            .OrderBy(x => x.StartUtc)
            .Select(x => new ArenaUpcoming(x.StartUtc, ToNextItem(x)))];
    }

    // Never the title: it carries the child's name and age, or who hired the venue.
    private static ArenaNextItem ToNextItem(WhatsOnItem item) => new(
        RotaFormat.LocalTime(item.StartUtc),
        string.IsNullOrWhiteSpace(item.Subtitle) ? item.CountsGuests ? "Private hire" : "Party" : item.Subtitle.Trim(),
        item.Room);

    private static ArenaRecord ToRecord(HallOfFameEntryDTO entry, int value, DateTime nowUtc)
    {
        DateTime played = RotaTime.ToVenueLocal(entry.PlayedAtUtc);
        int daysAgo = RotaTime.LocalDate(nowUtc).DayNumber - RotaTime.LocalDate(entry.PlayedAtUtc).DayNumber;
        string time = played.ToString("HH:mm", RotaFormat.Uk);

        // A weekday is only clear for the last week; "Saturday" further back could be any of them.
        (string first, string second, string brief) = daysAgo switch
        {
            0 => ("Today", time, $"today {time}"),
            < 7 => (played.ToString("dddd", RotaFormat.Uk), time, $"{played.ToString("ddd", RotaFormat.Uk)} {time}"),
            _ => (played.ToString("d MMMM", RotaFormat.Uk), played.ToString("yyyy", RotaFormat.Uk), played.ToString("d MMM yyyy", RotaFormat.Uk))
        };

        return new ArenaRecord(value, entry.GunId, GunLabel.For(entry.GunId, entry.PlayerName), GunLabel.NameOrNull(entry.PlayerName) is not null, [first, second], brief);
    }

    private static string Describe(HallOfFamePeriod period) => period switch
    {
        HallOfFamePeriod.Today => "today",
        HallOfFamePeriod.ThisWeek => "this week",
        HallOfFamePeriod.ThisMonth => "this month",
        _ => "of all time"
    };
}
