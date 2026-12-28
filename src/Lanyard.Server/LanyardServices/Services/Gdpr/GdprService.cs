using Lanyard.Application.Services.Demo;
using System.Security.Cryptography;
using System.Text;
using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using Lanyard.Application.Services.Scheduling;

namespace Lanyard.Application.Services.Gdpr;

public class GdprService : IGdprService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory;

    // For the steps that clear the whole account: the person's rows in every company, not just
    // the erasing admin's (whose tenant-aware contexts refuse to change another company's rows).
    // Every query on it is keyed to the one user being erased, and EraseUserDataAsync has
    // already checked this admin may erase them.
    private readonly ISystemDbContextFactory _wholeAccount;
    private readonly UserManager<UserProfile> _userManager;
    private readonly ISecurityService _securityService;
    private readonly IFileService _fileService;
    private readonly ILogger<GdprService> _logger;

    public GdprService(
        IDbContextFactory<ApplicationDbContext> factory,
        ISystemDbContextFactory wholeAccount,
        UserManager<UserProfile> userManager,
        ISecurityService securityService,
        IFileService fileService,
        ILogger<GdprService> logger)
    {
        _factory = factory;
        _wholeAccount = wholeAccount;
        _userManager = userManager;
        _securityService = securityService;
        _fileService = fileService;
        _logger = logger;
    }

    public async Task<Result<bool>> EraseUserDataAsync(string userId)
    {
        try
        {
            if (!await _securityService.IsCurrentUserInRoleAsync("Admin"))
            {
                return Result<bool>.Fail("You must be an administrator to perform this action!");
            }

            if (userId == ApplicationDbContext.SystemDeletedUserPlaceholderId || DemoAccounts.LoginUserIds.Contains(userId))
            {
                return Result<bool>.Fail("This account cannot be erased.");
            }

            UserProfile? user = await _userManager.FindByIdAsync(userId);

            // GetUserByIdAsync refuses users outside the admin's own company.
            if (user is null || !(await _securityService.GetUserByIdAsync(userId)).IsSuccess)
            {
                return Result<bool>.Fail("User not found!");
            }

            Result<UserProfile> performingAdminResult = await _securityService.GetCurrentUserProfileAsync();

            if (!performingAdminResult.IsSuccess || performingAdminResult.Data is null)
            {
                return Result<bool>.Fail("Unable to identify the administrator performing this action.");
            }

            // Written first and durably, before any destructive step: even if a later step
            // crashes partway through, this proves an erasure was attempted, when, and by whom.
            // Every step below is idempotent, so a partial failure is safely retried by the admin.
            Result<bool> auditResult = await WriteErasureAuditRecordAsync(user, performingAdminResult.Data);

            if (!auditResult.IsSuccess)
            {
                return Result<bool>.Fail($"Failed to record erasure audit trail: {auditResult.Error}");
            }

            Result<bool> documentsResult = await RemoveStaffDocumentsAsync(userId);

            if (!documentsResult.IsSuccess)
            {
                return Result<bool>.Fail($"Failed to remove staff documents: {documentsResult.Error}");
            }

            Result<bool> anonymizeResult = await AnonymizeAttributionAsync(userId);

            if (!anonymizeResult.IsSuccess)
            {
                return Result<bool>.Fail($"Failed to anonymize authored content: {anonymizeResult.Error}");
            }

            Result<bool> removalResult = await RemoveOwnedRecordsAsync(userId);

            if (!removalResult.IsSuccess)
            {
                return Result<bool>.Fail($"Failed to remove owned records: {removalResult.Error}");
            }

            IdentityResult identityResult = await _userManager.DeleteAsync(user);

            if (!identityResult.Succeeded)
            {
                string errors = string.Join(", ", identityResult.Errors.Select(e => e.Description));
                return Result<bool>.Fail($"Failed to delete user account: {errors}");
            }

            _logger.LogInformation(
                "Erased GDPR data for user {ErasedUserId}, performed by {PerformedByUserId}",
                userId,
                performingAdminResult.Data.Id);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GDPR erasure failed for user {UserId}", userId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    private async Task<Result<bool>> WriteErasureAuditRecordAsync(UserProfile user, UserProfile performingAdmin)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ctx.UserErasureRecords.Add(new UserErasureRecord
            {
                Id = Guid.NewGuid(),
                ErasedUserId = user.Id,
                ErasedEmailHash = HashEmail(user.NormalizedEmail ?? user.Email ?? user.Id),
                ErasedAtUtc = DateTime.UtcNow,
                PerformedByUserId = performingAdmin.Id,
                PerformedByUserName = performingAdmin.GetName()
            });

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    // Their right-to-work checks, ID and certificates: the rows and the files behind them.
    // Deleting the user would cascade the rows away on its own, but the files would be left
    // behind with nothing pointing at them (Security Issue 9.8). The rows are deactivated
    // first because FileService refuses to delete a file an active staff document still uses,
    // then each file goes through FileService, which removes the bytes from storage and the
    // now-inactive rows with them. Every step is safe to repeat if an earlier attempt failed.
    private async Task<Result<bool>> RemoveStaffDocumentsAsync(string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<StaffDocument> documents = await ctx.StaffDocuments
                .TagWith("The user's staff documents, to deactivate them when erasing the account")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            if (documents.Count == 0)
            {
                return Result<bool>.Ok(true);
            }

            foreach (StaffDocument document in documents)
            {
                document.IsActive = false;
            }

            await ctx.SaveChangesAsync();

            foreach (Guid fileId in documents.Select(x => x.FileMetadataId).Distinct())
            {
                Result<bool> deleted = await _fileService.DeleteRestrictedFileAsync(fileId, CancellationToken.None);

                if (deleted.IsSuccess)
                {
                    continue;
                }

                // Uploaded before staff documents were made restricted and somehow missed by the
                // migration that flagged them, or already deleted by an earlier attempt.
                if (await ctx.FileMetadata.AsNoTracking()
                    .TagWith("Whether the document's file is unrestricted, so it can be deleted as an ordinary file")
                    .TagWithCallSite()
                    .AnyAsync(x => x.Id == fileId && !x.IsRestricted))
                {
                    deleted = await _fileService.DeleteFileAsync(fileId, CancellationToken.None);
                }
                else if (!await ctx.FileMetadata.AsNoTracking()
                    .TagWith("Whether the document's file still exists, during account erasure")
                    .TagWithCallSite()
                    .AnyAsync(x => x.Id == fileId))
                {
                    continue;
                }

                if (!deleted.IsSuccess)
                {
                    _logger.LogWarning("Could not delete staff document file {FileId} while erasing {UserId}: {Error}", fileId, userId, deleted.Error);
                    return Result<bool>.Fail(deleted.Error ?? "A staff document's file couldn't be deleted.");
                }
            }

            // FileService removes the rows that pointed at each file; this catches any it didn't.
            await using ApplicationDbContext cleanup = await _factory.CreateDbContextAsync();
            cleanup.StaffDocuments.RemoveRange(await cleanup.StaffDocuments
                .TagWith("Staff documents left for the user after file removal, to delete them")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());
            await cleanup.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    private static string HashEmail(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.ToUpperInvariant())));

    // Content the user authored (DMX scenes, playlists, roles, uploads) is kept - only the
    // attribution linking it back to them is scrubbed. Two FKs (DmxScene/DmxSceneStep/
    // DmxSceneStepChannelValue.CreateByUserId, ApplicationRole.CreatedByUserId) are `required
    // string` and cannot be nulled, so they're repointed to the seeded placeholder account instead.
    private async Task<Result<bool>> AnonymizeAttributionAsync(string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _wholeAccount.CreateDbContextAsync();

            List<DmxScene> scenes = await ctx.DmxScenes
                .TagWith("DMX scenes the user created or edited, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.UpdateByUserId == userId)
                .ToListAsync();

            foreach (DmxScene scene in scenes)
            {
                if (scene.CreateByUserId == userId)
                {
                    scene.CreateByUserId = ApplicationDbContext.SystemDeletedUserPlaceholderId;
                }

                if (scene.UpdateByUserId == userId)
                {
                    scene.UpdateByUserId = null;
                }
            }

            List<DmxSceneStep> steps = await ctx.DmxSceneSteps
                .TagWith("DMX scene steps the user created or edited, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.UpdateByUserId == userId)
                .ToListAsync();

            foreach (DmxSceneStep step in steps)
            {
                if (step.CreateByUserId == userId)
                {
                    step.CreateByUserId = ApplicationDbContext.SystemDeletedUserPlaceholderId;
                }

                if (step.UpdateByUserId == userId)
                {
                    step.UpdateByUserId = null;
                }
            }

            List<DmxSceneStepChannelValue> channelValues = await ctx.DmxSceneStepChannelValues
                .TagWith("DMX step channel values the user created or edited, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.UpdateByUserId == userId)
                .ToListAsync();

            foreach (DmxSceneStepChannelValue channelValue in channelValues)
            {
                if (channelValue.CreateByUserId == userId)
                {
                    channelValue.CreateByUserId = ApplicationDbContext.SystemDeletedUserPlaceholderId;
                }

                if (channelValue.UpdateByUserId == userId)
                {
                    channelValue.UpdateByUserId = null;
                }
            }

            // The venue's lighting rig. The keys would otherwise delete the fixtures they created
            // (cascade) or block the delete altogether for ones they last edited.
            List<DmxFixture> fixtures = await ctx.DmxFixtures
                .TagWith("DMX fixtures the user created or edited, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.UpdateByUserId == userId)
                .ToListAsync();

            foreach (DmxFixture fixture in fixtures)
            {
                if (fixture.CreateByUserId == userId)
                {
                    fixture.CreateByUserId = ApplicationDbContext.SystemDeletedUserPlaceholderId;
                }

                if (fixture.UpdateByUserId == userId)
                {
                    fixture.UpdateByUserId = null;
                }
            }

            List<ApplicationRole> roles = await ctx.Roles
                .TagWith("Roles the user created, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreatedByUserId == userId)
                .ToListAsync();

            foreach (ApplicationRole role in roles)
            {
                role.CreatedByUserId = ApplicationDbContext.SystemDeletedUserPlaceholderId;
            }

            List<Playlist> playlists = await ctx.Playlists
                .TagWith("Playlists the user created or deleted, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.DeleteByUserId == userId)
                .ToListAsync();

            foreach (Playlist playlist in playlists)
            {
                if (playlist.CreateByUserId == userId)
                {
                    playlist.CreateByUserId = null;
                }

                if (playlist.DeleteByUserId == userId)
                {
                    playlist.DeleteByUserId = null;
                }
            }

            List<PlaylistSongMember> playlistSongMembers = await ctx.PlaylistSongMembers
                .TagWith("Playlist songs the user added or removed, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.DeleteByUserId == userId)
                .ToListAsync();

            foreach (PlaylistSongMember member in playlistSongMembers)
            {
                if (member.CreateByUserId == userId)
                {
                    member.CreateByUserId = null;
                }

                if (member.DeleteByUserId == userId)
                {
                    member.DeleteByUserId = null;
                }
            }

            List<Announcement> announcements = await ctx.Announcements
                .TagWith("Announcements the user created, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreatedByUserId == userId)
                .ToListAsync();

            foreach (Announcement announcement in announcements)
            {
                announcement.CreatedByUserId = null;
            }

            List<AudioClip> audioClips = await ctx.AudioClips
                .TagWith("Audio clips the user created, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreatedByUserId == userId)
                .ToListAsync();

            foreach (AudioClip audioClip in audioClips)
            {
                audioClip.CreatedByUserId = null;
            }

            List<VoicePreset> voicePresets = await ctx.VoicePresets
                .TagWith("Voice presets the user created, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreatedByUserId == userId)
                .ToListAsync();

            foreach (VoicePreset voicePreset in voicePresets)
            {
                voicePreset.CreatedByUserId = null;
            }

            List<AudioClipPlay> audioClipPlays = await ctx.AudioClipPlays
                .TagWith("Audio clip plays the user triggered, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.TriggeredByUserId == userId)
                .ToListAsync();

            foreach (AudioClipPlay audioClipPlay in audioClipPlays)
            {
                audioClipPlay.TriggeredByUserId = null;
            }

            List<ClientSelfTestRun> selfTestRuns = await ctx.ClientSelfTestRuns
                .TagWith("Kiosk self-test runs the user requested, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.RequestedByUserId == userId)
                .ToListAsync();

            foreach (ClientSelfTestRun selfTestRun in selfTestRuns)
            {
                selfTestRun.RequestedByUserId = null;
            }

            List<AudioClipSchedule> audioClipSchedules = await ctx.AudioClipSchedules
                .TagWith("Audio clip schedules the user created, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreatedByUserId == userId)
                .ToListAsync();

            foreach (AudioClipSchedule audioClipSchedule in audioClipSchedules)
            {
                audioClipSchedule.CreatedByUserId = null;
            }

            List<CourseAssignment> assignedByRows = await ctx.CourseAssignments
                .TagWith("Course assignments made by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.AssignedByUserId == userId)
                .ToListAsync();

            foreach (CourseAssignment assignment in assignedByRows)
            {
                assignment.AssignedByUserId = null;
            }

            // Documents they uploaded for other people stay with those people; only the
            // uploader's name is taken off them.
            List<StaffDocument> documentsUploaded = await ctx.StaffDocuments
                .TagWith("Staff documents uploaded by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UploadedByUserId == userId)
                .ToListAsync();

            foreach (StaffDocument document in documentsUploaded)
            {
                document.UploadedByUserId = ApplicationDbContext.SystemDeletedUserPlaceholderId;
            }

            List<FileMetadata> uploadedFiles = await ctx.FileMetadata
                .TagWith("Files uploaded by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UploadedBy == userId)
                .ToListAsync();

            foreach (FileMetadata file in uploadedFiles)
            {
                file.UploadedBy = null;
            }

            List<Folder> createdFolders = await ctx.Folders
                .TagWith("Folders created by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreatedBy == userId)
                .ToListAsync();

            foreach (Folder folder in createdFolders)
            {
                folder.CreatedBy = null;
            }

            List<ContractRequirement> updatedContracts = await ctx.ContractRequirements
                .TagWith("Contract requirements last updated by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (ContractRequirement contract in updatedContracts)
            {
                contract.UpdatedByUserId = null;
            }

            List<UserClockInPin> pinsSetByUser = await ctx.UserClockInPins
                .TagWith("Clock-in PINs set by the user for others, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.SetByUserId == userId)
                .ToListAsync();

            foreach (UserClockInPin pin in pinsSetByUser)
            {
                pin.SetByUserId = null;
            }

            List<StaffAvailability> availabilitySetByUser = await ctx.StaffAvailabilities
                .TagWith("Staff availability last set by the user for others, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (StaffAvailability availability in availabilitySetByUser)
            {
                availability.UpdatedByUserId = null;
            }

            List<StaffWorkPreference> preferencesSetByUser = await ctx.StaffWorkPreferences
                .TagWith("Work preferences last set by the user for others, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (StaffWorkPreference preference in preferencesSetByUser)
            {
                preference.UpdatedByUserId = null;
            }

            // Young worker dates they set for other people stay (the limits still apply), without
            // their name. Every company's - the whole account is going.
            List<YoungWorkerStatus> youngWorkerDatesSetByUser = await ctx.YoungWorkerStatuses
                .IgnoreQueryFilters()
                .TagWith("Young worker dates last set by the user, in every company, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (YoungWorkerStatus status in youngWorkerDatesSetByUser)
            {
                status.UpdatedByUserId = null;
            }

            List<PartyStaffingRule> staffingRulesSetByUser = await ctx.PartyStaffingRules
                .TagWith("Party staffing rules last set by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (PartyStaffingRule rule in staffingRulesSetByUser)
            {
                rule.UpdatedByUserId = null;
            }

            List<PartyRoomRule> roomRulesSetByUser = await ctx.PartyRoomRules
                .IgnoreQueryFilters()
                .TagWith("Party room rules last set by the user, in every company, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (PartyRoomRule rule in roomRulesSetByUser)
            {
                rule.UpdatedByUserId = null;
            }

            List<BookingImportPartyType> importTypesSetByUser = await ctx.BookingImportPartyTypes
                .IgnoreQueryFilters()
                .TagWith("Imported party types last set by the user, in every company, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (BookingImportPartyType type in importTypesSetByUser)
            {
                type.UpdatedByUserId = null;
            }

            List<PartyBookingRequest> requestsReadByUser = await ctx.PartyBookingRequests
                .IgnoreQueryFilters()
                .TagWith("Typed party requests the user marked as read, in every company, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.ReadByUserId == userId)
                .ToListAsync();

            foreach (PartyBookingRequest request in requestsReadByUser)
            {
                request.ForgetReader();
            }

            // Operations alerts they acknowledged or resolved stay as history, without their name.
            // Every company's: the alert rows aren't theirs, only the attribution.
            List<OperationsAlert> alertsHandledByUser = await ctx.OperationsAlerts
                .IgnoreQueryFilters()
                .TagWith("Operations alerts the user acknowledged or resolved, in every company, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.AcknowledgedByUserId == userId || x.ResolvedByUserId == userId)
                .ToListAsync();

            foreach (OperationsAlert alert in alertsHandledByUser)
            {
                if (alert.AcknowledgedByUserId == userId)
                {
                    alert.AcknowledgedByUserId = null;
                }

                if (alert.ResolvedByUserId == userId)
                {
                    alert.ResolvedByUserId = null;
                }
            }

            List<TemplateSuggestionRun> runsDismissedByUser = await ctx.TemplateSuggestionRuns
                .TagWith("Shift suggestion runs dismissed by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.DismissedByUserId == userId)
                .ToListAsync();

            foreach (TemplateSuggestionRun run in runsDismissedByUser)
            {
                run.DismissedByUserId = null;
            }

            List<ShiftTemplate> templatesTouchedByUser = await ctx.ShiftTemplates
                .TagWith("Shift templates the user created or edited, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.UpdateByUserId == userId)
                .ToListAsync();

            foreach (ShiftTemplate template in templatesTouchedByUser)
            {
                if (template.CreateByUserId == userId)
                {
                    template.CreateByUserId = null;
                }

                if (template.UpdateByUserId == userId)
                {
                    template.UpdateByUserId = null;
                }
            }

            List<RotaHoliday> holidaysTouchedByUser = await ctx.RotaHolidays
                .TagWith("Rota holidays the user created or edited, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.CreateByUserId == userId || x.UpdateByUserId == userId)
                .ToListAsync();

            foreach (RotaHoliday holiday in holidaysTouchedByUser)
            {
                if (holiday.CreateByUserId == userId)
                {
                    holiday.CreateByUserId = null;
                }

                if (holiday.UpdateByUserId == userId)
                {
                    holiday.UpdateByUserId = null;
                }
            }

            // Decisions and records this person made on other people's time off keep their
            // outcome but lose the name. Their own requests are removed in RemoveOwnedRecordsAsync.
            List<TimeOffRequest> timeOffActedOn = await ctx.TimeOffRequests
                .TagWith("Time off decided or requested by the user for others, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId != userId && (x.DecidedByUserId == userId || x.RequestedByUserId == userId))
                .ToListAsync();

            foreach (TimeOffRequest request in timeOffActedOn)
            {
                if (request.DecidedByUserId == userId)
                {
                    request.DecidedByUserId = null;
                }

                if (request.RequestedByUserId == userId)
                {
                    request.RequestedByUserId = null;
                }
            }

            List<TimeOffAllowance> allowancesUpdated = await ctx.TimeOffAllowances
                .TagWith("Time off allowances last updated by the user, to anonymise on erasure")
                .TagWithCallSite()
                .Where(x => x.UpdatedByUserId == userId)
                .ToListAsync();

            foreach (TimeOffAllowance allowance in allowancesUpdated)
            {
                allowance.UpdatedByUserId = null;
            }

            // Shift and timesheet history is retained (6 years), so it's re-pointed at the
            // placeholder account rather than deleted; future shifts are cancelled and an open
            // time entry is closed. Must run before the user row is
            // deleted - Shift.UserId is a Restrict FK precisely so this can't be skipped silently.
            // (The snapshot is discarded - erasure anonymises regardless of whether the account
            // delete that follows succeeds, the same as every other attribution scrubbed here.)
            _ = await ScheduleRetention.DetachUserAsync(ctx, userId, DateTime.UtcNow, gdprErasure: true);

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    // Real ownership, not attribution - these rows exist only because of this user
    // (mirrors ICourseAssignmentService.UnassignAllForUserAsync's per-user cleanup, but hard-deletes
    // rather than soft-deletes since the assignment itself is personal data being erased, not
    // content to keep). Removing CourseAssignment cascades to its CourseQuizAttempt/
    // CourseSectionProgress children via their required FKs - also this user's own personal data.
    private async Task<Result<bool>> RemoveOwnedRecordsAsync(string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _wholeAccount.CreateDbContextAsync();

            List<CourseAssignment> ownedAssignments = await ctx.CourseAssignments
                .TagWith("The user's own course assignments, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.CourseAssignments.RemoveRange(ownedAssignments);

            List<UserLocationMembership> memberships = await ctx.UserLocationMemberships
                .TagWith("The user's location memberships, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.UserLocationMemberships.RemoveRange(memberships);

            // Scheduling rows that exist only because of this person: their positions, their
            // clock-in PIN and any personal contract override. (Shifts and time entries, added by
            // later scheduling work, are retained-and-anonymised instead - see DATA_RETENTION.md.)
            List<UserPosition> userPositions = await ctx.UserPositions
                .TagWith("The user's staff positions, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.UserPositions.RemoveRange(userPositions);

            List<UserClockInPin> pins = await ctx.UserClockInPins
                .TagWith("The user's own clock-in PINs, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.UserClockInPins.RemoveRange(pins);

            List<KioskSignIn> kioskSignIns = await ctx.KioskSignIns
                .TagWith("The user's sign-ins on kiosks, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.KioskSignIns.RemoveRange(kioskSignIns);

            List<ContractRequirement> personalContracts = await ctx.ContractRequirements
                .TagWith("The user's personal contract requirements, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.ContractRequirements.RemoveRange(personalContracts);

            // Leave requests and personal allowances are the person's own records (see
            // DATA_RETENTION.md), so they go rather than being anonymised.
            List<TimeOffRequest> timeOffRequests = await ctx.TimeOffRequests
                .TagWith("The user's own time off requests, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.TimeOffRequests.RemoveRange(timeOffRequests);

            // Alerts about them (a missed clock-in, overdue training, an expiring document) say
            // something about that person, so they go rather than being anonymised.
            List<OperationsAlert> alertsAboutUser = await ctx.OperationsAlerts
                .IgnoreQueryFilters()
                .TagWith("Operations alerts about the user, in every company, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.SubjectUserId == userId)
                .ToListAsync();

            ctx.OperationsAlerts.RemoveRange(alertsAboutUser);

            // Product feedback they sent: their own words, so it goes with them.
            List<UserFeedback> feedback = await ctx.UserFeedback
                .TagWith("Product feedback the user sent, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.UserFeedback.RemoveRange(feedback);

            List<TimeOffAllowance> personalAllowances = await ctx.TimeOffAllowances
                .TagWith("The user's own time off allowances, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId)
                .ToListAsync();

            ctx.TimeOffAllowances.RemoveRange(personalAllowances);

            // When they said they can and can't work is theirs too. Every company's - the whole
            // account is going.
            ctx.StaffAvailabilities.RemoveRange(await ctx.StaffAvailabilities.IgnoreQueryFilters()
                .TagWith("The user's availability, in every company, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());
            ctx.StaffWorkPreferences.RemoveRange(await ctx.StaffWorkPreferences.IgnoreQueryFilters()
                .TagWith("The user's work preferences, in every company, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());
            ctx.YoungWorkerStatuses.RemoveRange(await ctx.YoungWorkerStatuses.IgnoreQueryFilters()
                .TagWith("The user's young worker status, in every company, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());
            ctx.ShiftTemplateSlotRegulars.RemoveRange(await ctx.ShiftTemplateSlotRegulars.IgnoreQueryFilters()
                .TagWith("The user's regular shift template slots, in every company, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());

            // Their devices and notification choices exist only for them.
            ctx.PushSubscriptions.RemoveRange(await ctx.PushSubscriptions
                .TagWith("The user's push subscriptions, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());
            ctx.NotificationPreferences.RemoveRange(await ctx.NotificationPreferences
                .TagWith("The user's notification preferences, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());
            ctx.AppInstallations.RemoveRange(await ctx.AppInstallations
                .TagWith("The user's app installations, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());

            // Calendar feed URLs are credentials for their shifts. Every company's, not just the
            // eraser's - the whole account is going.
            ctx.CalendarFeedTokens.RemoveRange(await ctx.CalendarFeedTokens.IgnoreQueryFilters()
                .TagWith("The user's calendar feed tokens, in every company, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());

            ctx.AgentAccessKeys.RemoveRange(await ctx.AgentAccessKeys.IgnoreQueryFilters()
                .TagWith("The user's AI agent keys, in every company, to delete on erasure")
                .TagWithCallSite()
                .Where(x => x.UserId == userId).ToListAsync());

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }
}
