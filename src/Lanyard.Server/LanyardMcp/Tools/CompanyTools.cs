using System.ComponentModel;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record CompanyLocation(int Id, int CompanyId, string Name);

public record CompanyDetails(int Id, string Name, string? ThemeColour, Guid? LogoFileId, Guid? BackgroundImageFileId, string SeasonalTheme, List<CompanyLocation> Locations);

public record OpeningTime(
    [property: Description("For example Monday.")] string Day,
    [property: Description("HH:mm")] string Opens,
    [property: Description("HH:mm")] string Closes);

public record FeatureSwitch(string Feature, string Name, string Description, List<int> OnAtLocationIds);

public record TwoFactorPerson(string UserId, string Name, bool TwoFactorOn);

public record TwoFactorPolicy(bool Required, string? RequiredSince, string? RequiredBy, List<TwoFactorPerson> People);

public record DemoStatus(string? LastReset);

// The locations a manager can add people at, and the Users page's two-factor setting.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class CompanyInfoTools(ICompanyLocationService companyLocations, ITwoFactorPolicyService twoFactor, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_locations_list", Title = "Locations", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every location of the company. A manager can add new people at any of them, but works with the rest of Lanyard at their own.")]
    public async Task<List<CompanyLocation>> LocationsAsync() =>
        [.. AgentCaller.Unwrap(await companyLocations.GetLocationsAsync(await caller.GetCompanyIdAsync())).Select(CompanyTools.Describe)];

    [McpServerTool(Name = "lanyard_two_factor_policy_get", Title = "Two-factor rule", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether the company makes two-factor authentication compulsory, and who has it on.")]
    public async Task<TwoFactorPolicy> TwoFactorAsync()
    {
        TwoFactorPolicyDto x = AgentCaller.Unwrap(await twoFactor.GetPolicyForCurrentCompanyAsync());

        return new TwoFactorPolicy(x.IsRequired, ToolFormat.OptionalDate(x.RequiredSince), x.RequiredByName, [.. x.Users.Select(u => new TwoFactorPerson(u.UserId, u.Name, u.IsEnabled))]);
    }

    [McpServerTool(Name = "lanyard_two_factor_policy_set", Title = "Change the two-factor rule", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes two-factor authentication compulsory for everyone in the company, or optional. While it's compulsory, people without it can only use the page that sets it up, and their AI agents stop working.")]
    public async Task<TwoFactorPolicy> SetTwoFactorAsync(bool required)
    {
        AgentCaller.Unwrap(await twoFactor.SetRequiredForCurrentCompanyAsync(required));

        return await TwoFactorAsync();
    }
}

// The Companies & Locations page. A company's Admin sees their own company; a platform admin sees
// every company, so ids are checked against the lists the page shows.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class CompanyTools(
    ICompanyLocationService companyLocations, ILocationOpeningHoursService openingHours, ICompanyFeatureService features, IDemoResetService demo, AgentCaller caller)
{
    private const string CompanyHelp = "For platform admins. Leave out for the company you're signed in to.";

    [McpServerTool(Name = "lanyard_companies_list", Title = "Companies", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The companies you can manage, with their branding and locations.")]
    public async Task<List<CompanyDetails>> ListAsync()
    {
        List<Company> companies = AgentCaller.Unwrap(await companyLocations.GetCompaniesAsync());
        List<Location> locations = AgentCaller.Unwrap(await companyLocations.GetLocationsAsync());

        return [.. companies.Select(x => Describe(x, locations))];
    }

    [McpServerTool(Name = "lanyard_companies_add", Title = "Add a company", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a company to Lanyard. Add its locations next.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<CompanyDetails> AddAsync(string name) => Describe(AgentCaller.Unwrap(await companyLocations.SaveCompanyAsync(new Company { Name = name })), []);

    [McpServerTool(Name = "lanyard_companies_update", Title = "Change a company", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a company's name, colour, images or seasonal theme. Only what you pass is changed.")]
    public async Task<CompanyDetails> UpdateAsync(
        string? name = null,
        [Description("Such as #C8102E. An empty string goes back to Lanyard's.")] string? themeColour = null,
        [Description("The id of an image in Files. An empty string removes the logo.")] string? logoFileId = null,
        [Description("The id of an image in Files, shown behind the sign-in page. An empty string removes it.")] string? backgroundImageFileId = null,
        [Description("Automatic, Off, Christmas, Halloween or NewYear")] string? seasonalTheme = null,
        [Description(CompanyHelp)] int? companyId = null)
    {
        Company current = await FindCompanyAsync(companyId);
        Company saved = AgentCaller.Unwrap(await companyLocations.SaveCompanyAsync(new Company
        {
            Id = current.Id,
            Name = name ?? current.Name,
            ThemeColorHex = ToolFormat.Text(themeColour, current.ThemeColorHex),
            LogoFileId = FileId(logoFileId, current.LogoFileId, nameof(logoFileId)),
            BackgroundImageFileId = FileId(backgroundImageFileId, current.BackgroundImageFileId, nameof(backgroundImageFileId)),
            SeasonalThemeSetting = seasonalTheme is null ? current.SeasonalThemeSetting : AgentCaller.ParseEnum<SeasonalThemeSetting>(seasonalTheme, nameof(seasonalTheme))
        }));

        return Describe(saved, AgentCaller.Unwrap(await companyLocations.GetLocationsAsync(saved.Id)));
    }

    [McpServerTool(Name = "lanyard_locations_add", Title = "Add a location", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a location. Lanyard switches its features on afterwards, so it starts with none.")]
    public async Task<CompanyLocation> AddLocationAsync(string name, [Description(CompanyHelp)] int? companyId = null) =>
        Describe(AgentCaller.Unwrap(await companyLocations.SaveLocationAsync(new Location { CompanyId = (await FindCompanyAsync(companyId)).Id, Name = name })));

    [McpServerTool(Name = "lanyard_locations_close", Title = "Remove a location", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes a location, so nobody can sign in to it. It can't be brought back, so check with your user first.")]
    public async Task<bool> RemoveLocationAsync(int locationId)
    {
        await RequireLocationAsync(locationId);

        return AgentCaller.Unwrap(await companyLocations.DeactivateLocationAsync(locationId));
    }

    [McpServerTool(Name = "lanyard_opening_hours_get", Title = "Opening hours", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A location's usual or holiday week. A day that isn't there is closed. If the whole holiday week is empty, school and bank holidays use the usual week. The holidays and closed days themselves are in lanyard_rota_holidays_list.")]
    public async Task<List<OpeningTime>> OpeningHoursAsync(
        [Description("Leave out for your current location.")] int? locationId = null,
        [Description("Usual, or Holiday for the week used on school and bank holidays.")] string week = "Usual") =>
        await DescribeHoursAsync(await FindLocationAsync(locationId), AgentCaller.ParseEnum<OpeningHoursWeek>(week, "week"));

    [McpServerTool(Name = "lanyard_opening_hours_set", Title = "Set opening hours", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Replaces a location's usual or holiday week; the other one stays as it is. Give every open day, because a day you leave out is closed. An empty holiday week removes it, so school and bank holidays use the usual week. A location can't have a holiday week without a usual one.")]
    public async Task<List<OpeningTime>> SetOpeningHoursAsync(
        OpeningTime[] hours,
        [Description("Leave out for your current location.")] int? locationId = null,
        [Description("Usual, or Holiday for the week used on school and bank holidays.")] string week = "Usual")
    {
        int location = await FindLocationAsync(locationId);
        OpeningHoursWeek which = AgentCaller.ParseEnum<OpeningHoursWeek>(week, "week");
        List<OpeningHoursWindow> windows = [.. hours.Select(x => new OpeningHoursWindow(
            AgentCaller.ParseEnum<DayOfWeek>(x.Day, "day"), AgentCaller.ParseTime(x.Opens, "opens"), AgentCaller.ParseTime(x.Closes, "closes")))];

        AgentCaller.Unwrap(await openingHours.SaveOpeningHoursAsync(
            location, which == OpeningHoursWeek.Usual ? windows : null, which == OpeningHoursWeek.Holiday ? windows : null));

        return await DescribeHoursAsync(location, which);
    }

    [McpServerTool(Name = "lanyard_features_list", Title = "Features at each location", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Which parts of Lanyard each location has.")]
    public async Task<List<FeatureSwitch>> FeaturesAsync([Description(CompanyHelp)] int? companyId = null) => await DescribeFeaturesAsync((await FindCompanyAsync(companyId)).Id);

    [McpServerTool(Name = "lanyard_features_set", Title = "Switch a feature on or off", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Switches a part of Lanyard on or off at one location. Nothing is deleted. If a feature's description says it needs a check first, ask your user whether that's done, even if they asked for every feature.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<List<FeatureSwitch>> SetFeatureAsync(int locationId, [Description("A feature from lanyard_features_list.")] string feature, bool on)
    {
        Location location = await RequireLocationAsync(locationId);
        AgentCaller.Unwrap(await features.SetFeatureEnabledAsync(
            await caller.GetScopeAsync(), locationId, AgentCaller.ParseEnum<CompanyFeature>(feature, nameof(feature)), on, await caller.GetUserIdAsync()));

        return await DescribeFeaturesAsync(location.CompanyId);
    }

    [McpServerTool(Name = "lanyard_demo_status", Title = "Public demo", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("When the public demo was last reset.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<DemoStatus> DemoAsync(CancellationToken cancellationToken) => new(ToolFormat.OptionalDateTime(await demo.GetLastResetUtcAsync(cancellationToken)));

    [McpServerTool(Name = "lanyard_demo_reset", Title = "Reset the public demo", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Wipes the public demo company and fills it with fresh sample data. Real companies aren't touched.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<bool> ResetDemoAsync(CancellationToken cancellationToken) => AgentCaller.Unwrap(await demo.ResetAsync(cancellationToken));

    internal static CompanyLocation Describe(Location x) => new(x.Id, x.CompanyId, x.Name);

    private static CompanyDetails Describe(Company x, List<Location> locations) => new(
        x.Id, x.Name, x.ThemeColorHex, x.LogoFileId, x.BackgroundImageFileId, x.SeasonalThemeSetting.ToString(), [.. locations.Where(l => l.CompanyId == x.Id).Select(Describe)]);

    private static Guid? FileId(string? value, Guid? current, string name) => value is null
        ? current
        : string.IsNullOrWhiteSpace(value) ? null : Guid.TryParse(value, out Guid id) ? id : throw new McpException($"{name} must be a file's id.");

    private async Task<Company> FindCompanyAsync(int? companyId)
    {
        int id = companyId ?? await caller.GetCompanyIdAsync();

        return AgentCaller.Unwrap(await companyLocations.GetCompaniesAsync()).FirstOrDefault(x => x.Id == id)
            ?? throw new McpException("You can't use that company. Call lanyard_companies_list.");
    }

    private async Task<Location> RequireLocationAsync(int locationId) =>
        AgentCaller.Unwrap(await companyLocations.GetLocationsAsync()).FirstOrDefault(x => x.Id == locationId)
            ?? throw new McpException("You can't use that location. Call lanyard_companies_list.");

    private async Task<int> FindLocationAsync(int? locationId) =>
        locationId is int id ? (await RequireLocationAsync(id)).Id : await caller.ResolveLocationAsync(null);

    private async Task<List<OpeningTime>> DescribeHoursAsync(int locationId, OpeningHoursWeek week) =>
        [.. AgentCaller.Unwrap(await openingHours.GetOpeningHoursAsync(locationId, week)).Select(x => new OpeningTime(x.DayOfWeek.ToString(), ToolFormat.Time(x.OpensAt), ToolFormat.Time(x.ClosesAt)))];

    private async Task<List<FeatureSwitch>> DescribeFeaturesAsync(int companyId)
    {
        CompanyFeatureGrid grid = AgentCaller.Unwrap(await features.GetFeatureGridAsync(companyId));

        return [.. grid.Features.Select(x => new FeatureSwitch(
            x.Feature.ToString(), x.Name, x.Description, [.. grid.Locations.Where(l => grid.IsEnabled(l.LocationId, x.Feature)).Select(l => l.LocationId)]))];
    }
}
