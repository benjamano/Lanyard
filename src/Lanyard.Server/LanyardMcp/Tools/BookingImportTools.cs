using System.ComponentModel;
using Lanyard.Application.Services.BookingImport;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ImportRunInfo(string Started, string? Finished, string Status, string StartedBy, int Seen, int Imported, int Updated, int Skipped, int Failed, string? Error);

public record ImportSettings(
    int LocationId, bool On,
    [property: Description("Whether a Just Step Online login is saved. The login itself is never shown.")] bool LoginSaved,
    int EveryHours, int FromHour, int ToHour, List<ImportRunInfo> RecentRuns);

public record ImportLoginTest(bool Works, string? Problem);

// The Booking import page. The stored login is never given to an agent, not even the username.
[McpServerToolType]
[Authorize(Roles = "Admin")]
[RequiresFeature(CompanyFeature.Parties)]
public class BookingImportTools(IBookingImportService import, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_booking_import_get", Title = "Booking import", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether a location's parties are brought in from Just Step Online, how often, and how the last 20 imports went.")]
    public async Task<ImportSettings> GetAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        BookingImportSettingsView saved = await LoadAsync(location);
        List<BookingImportRunView> runs = AgentCaller.Unwrap(await import.GetHistoryAsync(await caller.GetScopeAsync(), location));

        return new ImportSettings(location, saved.Enabled, saved.HasPassword && !string.IsNullOrWhiteSpace(saved.Username),
            saved.FrequencyHours, saved.ActiveStartHour, saved.ActiveEndHour, [.. runs.Select(Describe)]);
    }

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
        AgentText.DateAndTime(x.StartedAtUtc), AgentText.DateAndTime(x.CompletedAtUtc), x.Status.ToString(), x.Trigger.ToString(), x.BookingsSeen, x.Imported, x.Updated, x.Skipped, x.Failed, x.Error);
}
