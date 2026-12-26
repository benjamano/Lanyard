using System.Globalization;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using ModelContextProtocol;

namespace Lanyard.Mcp;

// Who the agent is acting as, and the small conversions every tool needs. McpException is the one
// exception whose message the SDK passes on to the agent.
public class AgentCaller(ICurrentUserAccessor currentUser, ICurrentLocationContext locationContext, ICompanyLocationService companyLocationService)
{
    public async Task<string> GetUserIdAsync() => Unwrap(await currentUser.GetCurrentUserIdAsync());

    public async Task<LocationScope> GetScopeAsync() => Unwrap(await locationContext.GetScopeAsync());

    // The locations this person can choose between: their company's for an Admin, otherwise the one
    // the key is for.
    public async Task<List<Location>> GetLocationsAsync()
    {
        LocationScope scope = await GetScopeAsync();
        List<Location> locations = Unwrap(await companyLocationService.GetLocationsAsync());

        return [.. locations.Where(x => x.IsActive && x.CompanyId == scope.CompanyId && (scope.IsAdmin || x.Id == scope.LocationId)).OrderBy(x => x.Name)];
    }

    // Locations aren't company-filtered in the database and an Admin's scope passes every location
    // check, so an id from an agent is always checked against the list above.
    public async Task<int> ResolveLocationAsync(int? locationId)
    {
        if (locationId is not int id)
        {
            return (await GetScopeAsync()).LocationId ?? throw new McpException("Say which location to use.");
        }

        return (await GetLocationsAsync()).Any(x => x.Id == id)
            ? id
            : throw new McpException("You can't use that location. Call lanyard_whoami to see the ones you can.");
    }

    public async Task<int> GetCompanyIdAsync() =>
        (await GetScopeAsync()).CompanyId ?? throw new McpException("Your key isn't for a company, so there is nothing here to use.");

    // Users aren't company-filtered in the database and the services let an Admin through to anyone,
    // so an id from an agent is checked here: anyone in the company for an Admin, and the people at
    // their own location for a Manager, as the Users page lists them.
    public async Task RequirePersonAsync(string userId)
    {
        LocationScope scope = await GetScopeAsync();
        List<Location> theirs = Unwrap(await companyLocationService.GetLocationsForUserAsync(userId));

        if (!theirs.Any(x => x.CompanyId == scope.CompanyId && (scope.IsAdmin || (scope.IsManager && x.Id == scope.LocationId))))
        {
            throw new McpException("There is no such person, or you don't look after them. Call lanyard_people_list for the ones you can use.");
        }
    }

    public static T Unwrap<T>(Result<T> result) =>
        result.IsSuccess ? result.Data! : throw new McpException(result.Error ?? "Lanyard couldn't do that.");

    public static DateOnly ParseDate(string value, string name) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
            ? date
            : throw new McpException($"{name} must be a date like 2027-01-31.");

    public static TimeOnly ParseTime(string value, string name) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly time)
            ? time
            : throw new McpException($"{name} must be a 24-hour time like 14:30.");

    public static TEnum ParseEnum<TEnum>(string value, string name) where TEnum : struct, Enum =>
        Enum.GetNames<TEnum>().FirstOrDefault(x => string.Equals(x, value.Trim(), StringComparison.OrdinalIgnoreCase)) is string match
            ? Enum.Parse<TEnum>(match)
            : throw new McpException($"{name} must be one of: {string.Join(", ", Enum.GetNames<TEnum>())}.");
}
