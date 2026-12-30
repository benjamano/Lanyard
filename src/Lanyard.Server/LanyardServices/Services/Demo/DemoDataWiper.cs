using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Demo;

// Deletes everything that belongs to the demo company, so DemoSeeder can put fresh sample data back.
//
// Every delete runs on a context whose tenant is the demo company, and ExecuteDelete honours the
// global company filters - so each statement below can only ever reach demo rows, however it's
// written. Order is children before parents (several FKs are Restrict).
internal static class DemoDataWiper
{
    public static async Task WipeAsync(DbContextOptions<ApplicationDbContext> options, int demoCompanyId, CancellationToken ct)
    {
        await using ApplicationDbContext ctx = new(options, new FixedTenantProvider(demoCompanyId));

        await EnsureIsDemoCompanyAsync(ctx, demoCompanyId, ct);

        // Training (the position requirements point at courses, so they go first)
        await ctx.StaffPositionRequiredCourses.TagWith("Demo wipe: delete all demo StaffPositionRequiredCourses rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CourseQuizAttemptAnswers.TagWith("Demo wipe: delete all demo CourseQuizAttemptAnswers rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CourseQuizAttempts.TagWith("Demo wipe: delete all demo CourseQuizAttempts rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CourseSectionProgresses.TagWith("Demo wipe: delete all demo CourseSectionProgresses rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CourseAssignments.TagWith("Demo wipe: delete all demo CourseAssignments rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CourseQuestionOptions.TagWith("Demo wipe: delete all demo CourseQuestionOptions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CourseQuestions.TagWith("Demo wipe: delete all demo CourseQuestions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CourseSections.TagWith("Demo wipe: delete all demo CourseSections rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Courses.TagWith("Demo wipe: delete all demo Courses rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Chat
        await ctx.ChatReports.TagWith("Demo wipe: delete all demo ChatReports rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ChatMessages.TagWith("Demo wipe: delete all demo ChatMessages rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ChatMembers.TagWith("Demo wipe: delete all demo ChatMembers rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ChatConversations.TagWith("Demo wipe: delete all demo ChatConversations rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ChatSuspensions.TagWith("Demo wipe: delete all demo ChatSuspensions rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Checklists (they point at positions and locations, so they go before both). Switched off
        // first: a page a visitor has open makes today's runs for active checklists, and a new run
        // would block the deletes. Then ticks first: their foreign key to the run's item is Restrict.
        await ctx.Checklists.TagWith("Demo wipe: switch off the demo checklists so no new runs are made").TagWithCallSite().ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
        await ctx.ChecklistCompletions.TagWith("Demo wipe: delete all demo ChecklistCompletions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ChecklistRunItems.TagWith("Demo wipe: delete all demo ChecklistRunItems rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ChecklistRuns.TagWith("Demo wipe: delete all demo ChecklistRuns rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ChecklistTasks.TagWith("Demo wipe: delete all demo ChecklistTasks rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Checklists.TagWith("Demo wipe: delete all demo Checklists rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Parties, with their settings, menus, printouts and booking import
        await ctx.PartyParentLinks.TagWith("Demo wipe: delete all demo PartyParentLinks rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyDaySteps.TagWith("Demo wipe: delete all demo PartyDaySteps rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyLaserGames.TagWith("Demo wipe: delete all demo PartyLaserGames rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyBookingRequests.TagWith("Demo wipe: delete all demo PartyBookingRequests rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyBookings.TagWith("Demo wipe: delete all demo PartyBookings rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.BookingImportPartyTypes.TagWith("Demo wipe: delete all demo BookingImportPartyTypes rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyMenuItems.TagWith("Demo wipe: delete all demo PartyMenuItems rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyRoomRules.TagWith("Demo wipe: delete all demo PartyRoomRules rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyRooms.TagWith("Demo wipe: delete all demo PartyRooms rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyLocationSettings.TagWith("Demo wipe: delete all demo PartyLocationSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyDocumentTemplates.TagWith("Demo wipe: delete all demo PartyDocumentTemplates rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.BookedSessions.TagWith("Demo wipe: delete all demo BookedSessions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.BookingImportRuns.TagWith("Demo wipe: delete all demo BookingImportRuns rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.BookingImportSettings.TagWith("Demo wipe: delete all demo BookingImportSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Rota and time off
        await ctx.ShiftClaims.TagWith("Demo wipe: delete all demo ShiftClaims rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.TimeEntries.TagWith("Demo wipe: delete all demo TimeEntries rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Shifts.TagWith("Demo wipe: delete all demo Shifts rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.TemplateSuggestionRuns.TagWith("Demo wipe: delete all demo TemplateSuggestionRuns rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ShiftTemplateSlotRegulars.TagWith("Demo wipe: delete all demo ShiftTemplateSlotRegulars rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ShiftTemplateSlots.TagWith("Demo wipe: delete all demo ShiftTemplateSlots rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ShiftTemplates.TagWith("Demo wipe: delete all demo ShiftTemplates rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.RotaHolidays.TagWith("Demo wipe: delete all demo RotaHolidays rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PartyStaffingRules.TagWith("Demo wipe: delete all demo PartyStaffingRules rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ClockInTerminals.TagWith("Demo wipe: delete all demo ClockInTerminals rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.LocationSchedulingSettings.TagWith("Demo wipe: delete all demo LocationSchedulingSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.LocationOpeningHours.TagWith("Demo wipe: delete all demo LocationOpeningHours rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.LaserGuns.TagWith("Demo wipe: delete all demo LaserGuns rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.TimeOffRequests.TagWith("Demo wipe: delete all demo TimeOffRequests rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.TimeOffAllowances.TagWith("Demo wipe: delete all demo TimeOffAllowances rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.TimeOffTypes.TagWith("Demo wipe: delete all demo TimeOffTypes rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.StaffAvailabilities.TagWith("Demo wipe: delete all demo StaffAvailabilities rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.StaffWorkPreferences.TagWith("Demo wipe: delete all demo StaffWorkPreferences rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.YoungWorkerStatuses.TagWith("Demo wipe: delete all demo YoungWorkerStatuses rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.UserPositions.TagWith("Demo wipe: delete all demo UserPositions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ContractRequirements.TagWith("Demo wipe: delete all demo ContractRequirements rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.StaffPositions.TagWith("Demo wipe: delete all demo StaffPositions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CompanySchedulingSettings.TagWith("Demo wipe: delete all demo CompanySchedulingSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Staff documents and onboarding
        await ctx.StaffDocuments.TagWith("Demo wipe: delete all demo StaffDocuments rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.StaffDocumentTypes.TagWith("Demo wipe: delete all demo StaffDocumentTypes rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CompanyOnboardingStandingAttachments.TagWith("Demo wipe: delete all demo CompanyOnboardingStandingAttachments rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.CompanyOnboardingSettings.TagWith("Demo wipe: delete all demo CompanyOnboardingSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        await ctx.Announcements.TagWith("Demo wipe: delete all demo Announcements rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        await ctx.DashboardWidgets.TagWith("Demo wipe: delete all demo DashboardWidgets rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Dashboards.TagWith("Demo wipe: delete all demo Dashboards rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Automation
        await ctx.AutomationRuleActionExecutions.TagWith("Demo wipe: delete all demo AutomationRuleActionExecutions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.AutomationRuleExecutions.TagWith("Demo wipe: delete all demo AutomationRuleExecutions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.AutomationRuleActions.TagWith("Demo wipe: delete all demo AutomationRuleActions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.AutomationRuleConditions.TagWith("Demo wipe: delete all demo AutomationRuleConditions rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.AutomationRules.TagWith("Demo wipe: delete all demo AutomationRules rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // DMX, game results, projection, kiosks
        await ctx.DmxSceneStepChannelValues.TagWith("Demo wipe: delete all demo DmxSceneStepChannelValues rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.DmxSceneSteps.TagWith("Demo wipe: delete all demo DmxSceneSteps rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.DmxScenes.TagWith("Demo wipe: delete all demo DmxScenes rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.DmxFixtures.TagWith("Demo wipe: delete all demo DmxFixtures rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.DmxClientOutputStates.TagWith("Demo wipe: delete all demo DmxClientOutputStates rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        // This context can also see the shared built-in definitions, so only delete the company's own.
        await ctx.DmxFixtureModeChannelColorRanges.TagWith("Demo wipe: delete the demo company's own DmxFixtureModeChannelColorRanges rows, not shared built-ins").TagWithCallSite().Where(x => x.ModeChannel!.Mode!.Definition!.CompanyId != null).ExecuteDeleteAsync(ct);
        await ctx.DmxFixtureModeChannels.TagWith("Demo wipe: delete the demo company's own DmxFixtureModeChannels rows, not shared built-ins").TagWithCallSite().Where(x => x.Mode!.Definition!.CompanyId != null).ExecuteDeleteAsync(ct);
        await ctx.DmxFixtureModes.TagWith("Demo wipe: delete the demo company's own DmxFixtureModes rows, not shared built-ins").TagWithCallSite().Where(x => x.Definition!.CompanyId != null).ExecuteDeleteAsync(ct);
        await ctx.DmxFixtureDefinitions.TagWith("Demo wipe: delete the demo company's own DmxFixtureDefinitions rows, not shared built-ins").TagWithCallSite().Where(x => x.CompanyId != null).ExecuteDeleteAsync(ct);
        await ctx.GameResultPlayerScores.TagWith("Demo wipe: delete all demo GameResultPlayerScores rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.GameResults.TagWith("Demo wipe: delete all demo GameResults rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ClientProjectionSettings.TagWith("Demo wipe: delete all demo ClientProjectionSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Set<ProjectionProgramParameterValue>().TagWith("Demo wipe: delete all demo ProjectionProgramParameterValue rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ProjectionProgramSteps.TagWith("Demo wipe: delete all demo ProjectionProgramSteps rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ProjectionPrograms.TagWith("Demo wipe: delete all demo ProjectionPrograms rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ClientAvailableScreens.TagWith("Demo wipe: delete all demo ClientAvailableScreens rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ClientAvailableVideoDevices.TagWith("Demo wipe: delete all demo ClientAvailableVideoDevices rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ClientAvailableDmxDevices.TagWith("Demo wipe: delete all demo ClientAvailableDmxDevices rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ClientAvailableNetworkInterfaces.TagWith("Demo wipe: delete all demo ClientAvailableNetworkInterfaces rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ClientAvailableAudioDevices.TagWith("Demo wipe: delete all demo ClientAvailableAudioDevices rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.ZoneScoreboardSettings.TagWith("Demo wipe: delete all demo ZoneScoreboardSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Clients.TagWith("Demo wipe: delete all demo Clients rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Music (dayparts point at playlists, so they go first)
        await ctx.MusicDayparts.TagWith("Demo wipe: delete all demo MusicDayparts rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.MusicSchedules.TagWith("Demo wipe: delete all demo MusicSchedules rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.PlaylistSongMembers.TagWith("Demo wipe: delete all demo PlaylistSongMembers rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Playlists.TagWith("Demo wipe: delete all demo Playlists rows").TagWithCallSite().ExecuteDeleteAsync(ct);
        await ctx.Songs.TagWith("Demo wipe: delete all demo Songs rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Voice presets can belong to a location, so one left behind stops the reset deleting a
        // location a visitor added. No demo clip can be using one: making a clip needs an upload.
        await ctx.VoicePresets.TagWith("Demo wipe: delete all demo VoicePresets rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        // Files: uploads are blocked in the demo, but anything seeded goes. Folders nest, so they
        // go leaves-first.
        await ctx.FileMetadata.TagWith("Demo wipe: delete all demo FileMetadata rows").TagWithCallSite().ExecuteDeleteAsync(ct);

        while (await ctx.Folders.TagWith("Demo wipe: any demo folders left to delete").TagWithCallSite().AnyAsync(ct))
        {
            await ctx.Folders
                .TagWith("Demo wipe: delete demo folders that have no child folders (leaves first)")
                .TagWithCallSite()
                .Where(f => !ctx.Folders.Any(child => child.ParentFolderId == f.Id))
                .ExecuteDeleteAsync(ct);
        }

        await ctx.AppSettings.TagWith("Demo wipe: delete all demo AppSettings rows").TagWithCallSite().ExecuteDeleteAsync(ct);
    }

    // The last line of defence against pointing this at a real customer: whatever the caller
    // passed, refuse unless that company is flagged as the demo and isn't Play2Day.
    private static async Task EnsureIsDemoCompanyAsync(ApplicationDbContext ctx, int companyId, CancellationToken ct)
    {
        bool isDemo = await ctx.Companies.TagWith("Safety check: is this company flagged as the demo company before wiping").TagWithCallSite().AnyAsync(x => x.Id == companyId && x.IsDemo, ct);

        if (!isDemo || companyId == ApplicationDbContext.SeedPlay2DayCompanyId)
        {
            throw new InvalidOperationException($"Refusing to wipe company {companyId}: it isn't the demo company.");
        }
    }
}
