using System.ComponentModel;
using Lanyard.Application.Services.BookingImport;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ImportRunInfo(string Started, string? Finished, string Status, string StartedBy, int Seen, int Imported, int Updated, int Skipped, int Failed, string? Error,
    [property: Description("Bookings counted into sessions, how many sessions changed, and what went wrong with them.")] int SessionBookings, int SessionsChanged, string? SessionsError);

public record ImportSettings(
    int LocationId, bool On,
    [property: Description("Whether a Just Step Online login is saved. The login itself is never shown.")] bool LoginSaved,
    int EveryHours, int FromHour, int ToHour, List<ImportRunInfo> RecentRuns, ImportChoices BringIn);

public record ImportChoices(
    bool PrivateHires, bool Food,
    [property: Description("Requests customers typed when booking, which may mention allergies. Staff read them on the party's page; agents can't.")] bool TypedRequests,
    bool ContactEmails,
    [property: Description("How many people are booked into sessions, as totals without names.")] bool BookedSessions, int UpcomingSessionBookings, List<ImportPartyType> PartyTypes);

public record ImportPartyType(string JustStepType, [property: Description("Party, PlayOnly, LaserTagAndPlay or LaserTagOnly. The last three are private hires.")] string CountsAs, int UpcomingParties);

public record ImportLoginTest(bool Works, string? Problem);

// The Booking import page. The stored login is never given to an agent, not even the username.
[McpServerToolType]
[Authorize(Roles = "Admin")]
[RequiresFeature(CompanyFeature.Parties)]
public class BookingImportTools(IBookingImportService import, AgentCaller caller)
{
    private const string Party = "Party";

    [McpServerTool(Name = "lanyard_booking_import_get", Title = "Booking import", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether a location's parties are brought in from Just Step Online, how often, and how the last 20 imports went.")]
    public async Task<ImportSettings> GetAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        BookingImportSettingsView saved = await LoadAsync(location);
        BookingImportChoicesView choices = AgentCaller.Unwrap(await import.GetChoicesAsync(await caller.GetScopeAsync(), location));
        List<BookingImportRunView> runs = AgentCaller.Unwrap(await import.GetHistoryAsync(await caller.GetScopeAsync(), location));

        return new ImportSettings(location, saved.Enabled, saved.HasPassword && !string.IsNullOrWhiteSpace(saved.Username),
            saved.FrequencyHours, saved.ActiveStartHour, saved.ActiveEndHour, [.. runs.Select(Describe)], new ImportChoices(
                choices.Hires, choices.Food, choices.Requests, choices.Email, choices.Sessions, choices.UpcomingSessionBookings, [.. choices.Types.Select(x => new ImportPartyType(x.PartyType, x.HireKind?.ToString() ?? Party, x.Upcoming))]));
    }

    [McpServerTool(Name = "lanyard_booking_import_bring_in", Title = "Change what the booking import brings in", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes what comes in as well as a location's parties from Just Step Online, from the next import. Only what you pass is changed.")]
    public async Task<ImportSettings> BringInAsync(
        [Description("Mark parties as private hires, by what their party type counts as.")] bool? privateHires = null,
        [Description("Set hot or cold food from what was ordered.")] bool? food = null,
        [Description("Requests customers typed when booking. Switching this off deletes the ones already brought in at the location.")] bool? typedRequests = null,
        [Description("The contact's email, where the party has none.")] bool? contactEmails = null,
        [Description("How many people are booked into sessions, such as open play, as totals. Switching this off hides the ones still to come.")] bool? bookedSessions = null,
        [Description("One party type to change, as Just Step Online writes it. See lanyard_booking_import_get.")] string? justStepType = null,
        [Description("What that type counts as: Party, or for a private hire PlayOnly, LaserTagAndPlay or LaserTagOnly.")] string? countsAs = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        if (justStepType is null != countsAs is null)
        {
            throw new McpException("Pass justStepType and countsAs together.");
        }

        int location = await caller.ResolveLocationAsync(locationId);
        BookingImportChoicesView saved = AgentCaller.Unwrap(await import.GetChoicesAsync(await caller.GetScopeAsync(), location));
        List<BookingImportTypeInput> types = [];

        if (justStepType is not null && countsAs is not null)
        {
            types.Add(new BookingImportTypeInput(justStepType,
                string.Equals(countsAs, Party, StringComparison.OrdinalIgnoreCase) ? null : AgentCaller.ParseEnum<PrivateHireKind>(countsAs, nameof(countsAs))));
        }

        AgentCaller.Unwrap(await import.SaveChoicesAsync(await caller.GetScopeAsync(), new BookingImportChoicesInput(
            location, privateHires ?? saved.Hires, food ?? saved.Food, typedRequests ?? saved.Requests, contactEmails ?? saved.Email, bookedSessions ?? saved.Sessions, types), await caller.GetUserIdAsync()));

        return await GetAsync(location);
    }

    [McpServerTool(Name = "lanyard_booking_import_past_sessions", Title = "Bring in past sessions", Destructive = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description("Counts how many people were booked into past sessions, from a day up to a week ago, as totals only. Booked sessions must be switched on. "
        + "A year takes about a minute. If this stops waiting it still finishes: see the runs in lanyard_booking_import_get.")]
    public async Task<ImportRunInfo> PastSessionsAsync(
        [Description("First day, yyyy-MM-dd. 2021-01-01 is the earliest.")] string from,
        [Description("Leave out for your current location.")] int? locationId = null) =>
        Describe(AgentCaller.Unwrap(await import.BringInPastSessionsAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), AgentCaller.ParseDate(from, nameof(from)))));

    [McpServerTool(Name = "lanyard_booking_import_update", Title = "Change booking import", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Switches a location's booking import on or off, changes when it runs, or saves a new Just Step Online login. Only what you pass is changed. "
        + "The person can enter the login on Lanyard's Booking import page instead of giving it to you, which is safer.")]
    public async Task<ImportSettings> UpdateAsync(
        bool? on = null,
        [Description("Hours between imports, 1 to 24.")] int? everyHours = null,
        [Description("Hour of the day it starts running, 0 to 23.")] int? fromHour = null,
        [Description("Hour of the day it stops.")] int? toHour = null,
        [Description("A new Just Step Online email.")] string? newUsername = null,
        [Description("A new Just Step Online password.")] string? newPassword = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        BookingImportSettingsView saved = await LoadAsync(location);
        AgentCaller.Unwrap(await import.SaveSettingsAsync(await caller.GetScopeAsync(), new BookingImportSettingsInput(
            location, on ?? saved.Enabled, newUsername ?? saved.Username, string.IsNullOrWhiteSpace(newPassword) ? null : newPassword,
            everyHours ?? saved.FrequencyHours, fromHour ?? saved.ActiveStartHour, toHour ?? saved.ActiveEndHour), await caller.GetUserIdAsync()));

        return await GetAsync(location);
    }

    [McpServerTool(Name = "lanyard_booking_import_test_login", Title = "Test the booking import login", ReadOnly = true, OpenWorld = true, UseStructuredContent = true)]
    [Description("Checks that the saved login still works by signing in to Just Step Online. Doesn't import anything.")]
    public async Task<ImportLoginTest> TestAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        Result<bool> tested = await import.TestConnectionAsync(await caller.GetScopeAsync(), location, (await LoadAsync(location)).Username, null);

        return new ImportLoginTest(tested.IsSuccess && tested.Data, tested.Error);
    }

    [McpServerTool(Name = "lanyard_booking_import_run", Title = "Import bookings now", Destructive = true, OpenWorld = true, UseStructuredContent = true)]
    [Description("Brings a location's parties in from Just Step Online now, adding new ones and updating ones already imported. It can take a minute or so.")]
    public async Task<ImportRunInfo> RunAsync([Description("Leave out for your current location.")] int? locationId = null) =>
        Describe(AgentCaller.Unwrap(await import.RunNowAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId))));

    private async Task<BookingImportSettingsView> LoadAsync(int location) => AgentCaller.Unwrap(await import.GetSettingsAsync(await caller.GetScopeAsync(), location));

    private static ImportRunInfo Describe(BookingImportRunView x) => new(
        AgentText.DateAndTime(x.StartedAtUtc), AgentText.DateAndTime(x.CompletedAtUtc), x.Status.ToString(), x.Trigger.ToString(), x.BookingsSeen, x.Imported, x.Updated, x.Skipped, x.Failed, x.Error,
        x.SessionsSeen, x.SessionsChanged, x.SessionsError);
}
