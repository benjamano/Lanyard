using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Contracts;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Lanyard.Infrastructure.DTO.ZoneScoreboard;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using System.Reflection;

namespace Lanyard.Infrastructure.DataAccess
{
    public class ApplicationDbContext : IdentityDbContext<UserProfile, ApplicationRole, string>, IDataProtectionKeyContext
    {
        public const string SeedAdminUserId = "dev-admin-user";
        public const string SeedAdminRoleId = "dev-role-admin";
        public const string SeedManagerRoleId = "dev-role-manager";
        public const string SeedStaffRoleId = "dev-role-staff";
        public const string SeedCanControlMusicRoleId = "dev-role-can-control-music";
        public const string SeedCanManageDmxSystemsRoleId = "dev-role-can-manage-dmx-systems";
        public const string SeedCanManageFilesRoleId = "dev-role-can-manage-files";
        public const string SeedCanPostAnnouncementsRoleId = "dev-role-can-post-announcements";
        public const string SeedCanPlayAudioClipsRoleId = "dev-role-can-play-audio-clips";
        public const string SeedCanManagePlaylistsRoleId = "dev-role-can-manage-playlists";
        public const string SeedCanUseAiAgentsRoleId = "dev-role-can-use-ai-agents";
        public const string SeedPlatformAdminRoleId = "dev-role-platform-admin";
        public const string SystemDeletedUserPlaceholderId = "system-deleted-user-placeholder";
        public const int SeedPlay2DayCompanyId = 1;
        public const int SeedIpswichLocationId = 1;
        public const int SeedWisbechLocationId = 2;
        public static readonly DateTime SeedRoleCreateDateUtc = new DateTime(2026, 03, 11, 0, 0, 0, DateTimeKind.Utc);

        public ApplicationDbContext() : base() { }

        // A context built without a tenant provider is a "system" context: no company filter, and
        // new company-owned rows default to Play2Day. Only tests, design-time tooling and the
        // system factory used by singletons/hosted services should end up here.
        [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : this(options, null)
        {
        }

        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, ITenantProvider? tenant)
            : base(options)
        {
            _tenant = tenant;
        }

        private readonly ITenantProvider? _tenant;

        // Read by the global query filters below. EF re-evaluates these per query against the
        // context instance, so one compiled model serves every tenant.
        public bool TenantFilterDisabled => _tenant is null || _tenant.IsSystem;

        // -1 matches nothing: a signed-in caller we couldn't tie to a company sees no rows.
        public int TenantCompanyId => _tenant?.CompanyId ?? -1;

        public DbSet<Song> Songs { get; set; }
        public DbSet<Playlist> Playlists { get; set; }
        public DbSet<PlaylistSongMember> PlaylistSongMembers { get; set; }
        public DbSet<Client> Clients { get; set; }
        public DbSet<ClientRelease> ClientReleases { get; set; }
        public DbSet<ClientProjectionSettings> ClientProjectionSettings { get; set; }
        public DbSet<ClientHealthSnapshot> ClientHealthSnapshots { get; set; }
        public DbSet<ClientCredential> ClientCredentials { get; set; }
        public DbSet<ClientEnrolmentRequest> ClientEnrolmentRequests { get; set; }
        public DbSet<ClientSelfTestRun> ClientSelfTestRuns { get; set; }
        public DbSet<ClientSelfTestCheck> ClientSelfTestChecks { get; set; }
        public DbSet<KioskSignIn> KioskSignIns { get; set; }
        public DbSet<KioskActivity> KioskActivities { get; set; }
        public DbSet<KioskEvent> KioskEvents { get; set; }
        public DbSet<ProjectionProgram> ProjectionPrograms { get; set; }
        public DbSet<ProjectionProgramStep> ProjectionProgramSteps { get; set; }
        public DbSet<ClientAvailableScreen> ClientAvailableScreens { get; set; }
        public DbSet<ProjectionProgramStepTemplate> ProjectionProgramStepTemplates { get; set; }
        public DbSet<ProjectionProgramStepTemplateParameter> ProjectionProgramStepTemplateParameters { get; set; }
        public DbSet<ShowRevision> ShowRevisions { get; set; }
        public DbSet<ShowScene> ShowScenes { get; set; }
        public DbSet<ShowSceneLayer> ShowSceneLayers { get; set; }
        public DbSet<ClientProjectionScheduleSlot> ClientProjectionScheduleSlots { get; set; }
        public DbSet<Dashboard> Dashboards { get; set; }
        public DbSet<DashboardWidget> DashboardWidgets { get; set; }
        public DbSet<FileMetadata> FileMetadata { get; set; }
        public DbSet<Folder> Folders { get; set; }
        public DbSet<AutomationRule> AutomationRules { get; set; }
        public DbSet<AutomationRuleAction> AutomationRuleActions { get; set; }
        public DbSet<AutomationRuleCondition> AutomationRuleConditions { get; set; }
        public DbSet<AutomationRuleExecution> AutomationRuleExecutions { get; set; }
        public DbSet<AutomationRuleActionExecution> AutomationRuleActionExecutions { get; set; }
        public DbSet<AppSetting> AppSettings { get; set; }
        public DbSet<Company> Companies { get; set; }
        public DbSet<Location> Locations { get; set; }
        public DbSet<UserLocationMembership> UserLocationMemberships { get; set; }
        public DbSet<ClientAvailableDmxDevice> ClientAvailableDmxDevices { get; set; }
        public DbSet<DmxScene> DmxScenes { get; set; }
        public DbSet<DataProtectionKey> DataProtectionKeys { get; set; }
        public DbSet<ZoneScoreboardSettings> ZoneScoreboardSettings { get; set; }
        public DbSet<ClientAvailableNetworkInterface> ClientAvailableNetworkInterfaces { get; set; }
        public DbSet<ClientAvailableVideoDevice> ClientAvailableVideoDevices { get; set; }
        public DbSet<ClientAvailableAudioDevice> ClientAvailableAudioDevices { get; set; }
        public DbSet<DmxSceneStep> DmxSceneSteps { get; set; }
        public DbSet<DmxSceneStepChannelValue> DmxSceneStepChannelValues { get; set; }
        public DbSet<DmxFixture> DmxFixtures { get; set; }
        public DbSet<DmxClientOutputState> DmxClientOutputStates { get; set; }
        public DbSet<DmxFixtureDefinition> DmxFixtureDefinitions { get; set; }
        public DbSet<DmxFixtureMode> DmxFixtureModes { get; set; }
        public DbSet<DmxFixtureModeChannel> DmxFixtureModeChannels { get; set; }
        public DbSet<DmxFixtureModeChannelColorRange> DmxFixtureModeChannelColorRanges { get; set; }
        public DbSet<Course> Courses { get; set; }
        public DbSet<CourseSection> CourseSections { get; set; }
        public DbSet<CourseQuestion> CourseQuestions { get; set; }
        public DbSet<CourseQuestionOption> CourseQuestionOptions { get; set; }
        public DbSet<CourseAssignment> CourseAssignments { get; set; }
        public DbSet<CourseQuizAttempt> CourseQuizAttempts { get; set; }
        public DbSet<CourseQuizAttemptAnswer> CourseQuizAttemptAnswers { get; set; }
        public DbSet<CourseSectionProgress> CourseSectionProgresses { get; set; }
        public DbSet<UserErasureRecord> UserErasureRecords { get; set; }
        public DbSet<GameResult> GameResults { get; set; }
        public DbSet<GameResultPlayerScore> GameResultPlayerScores { get; set; }
        public DbSet<PacketRecording> PacketRecordings { get; set; }
        public DbSet<Announcement> Announcements { get; set; }
        public DbSet<StaffDocumentType> StaffDocumentTypes { get; set; }
        public DbSet<StaffDocument> StaffDocuments { get; set; }
        public DbSet<CompanyOnboardingSettings> CompanyOnboardingSettings { get; set; }
        public DbSet<LocationFeatureSetting> LocationFeatureSettings { get; set; }
        public DbSet<CompanyOnboardingStandingAttachment> CompanyOnboardingStandingAttachments { get; set; }
        public DbSet<StaffPosition> StaffPositions { get; set; }
        public DbSet<UserPosition> UserPositions { get; set; }
        public DbSet<StaffPositionRequiredCourse> StaffPositionRequiredCourses { get; set; }
        public DbSet<ContractRequirement> ContractRequirements { get; set; }
        public DbSet<UserClockInPin> UserClockInPins { get; set; }
        public DbSet<StaffAvailability> StaffAvailabilities { get; set; }
        public DbSet<StaffWorkPreference> StaffWorkPreferences { get; set; }
        public DbSet<YoungWorkerStatus> YoungWorkerStatuses { get; set; }
        public DbSet<ShiftTemplate> ShiftTemplates { get; set; }
        public DbSet<PartyStaffingRule> PartyStaffingRules { get; set; }
        public DbSet<ShiftTemplateSlot> ShiftTemplateSlots { get; set; }
        public DbSet<ShiftTemplateSlotRegular> ShiftTemplateSlotRegulars { get; set; }
        public DbSet<TemplateSuggestionRun> TemplateSuggestionRuns { get; set; }
        public DbSet<RotaHoliday> RotaHolidays { get; set; }
        public DbSet<OperationsAlert> OperationsAlerts { get; set; }
        public DbSet<Checklist> Checklists { get; set; }
        public DbSet<ChecklistTask> ChecklistTasks { get; set; }
        public DbSet<ChecklistRun> ChecklistRuns { get; set; }
        public DbSet<ChecklistRunItem> ChecklistRunItems { get; set; }
        public DbSet<ChecklistCompletion> ChecklistCompletions { get; set; }
        public DbSet<CompanySchedulingSettings> CompanySchedulingSettings { get; set; }
        public DbSet<Shift> Shifts { get; set; }
        public DbSet<ClockInTerminal> ClockInTerminals { get; set; }
        public DbSet<CalendarFeedToken> CalendarFeedTokens { get; set; }
        public DbSet<AgentAccessKey> AgentAccessKeys { get; set; }
        public DbSet<AgentOAuthToken> AgentOAuthTokens { get; set; }
        public DbSet<AgentOAuthClient> AgentOAuthClients { get; set; }
        public DbSet<TimeEntry> TimeEntries { get; set; }
        public DbSet<TimeOffType> TimeOffTypes { get; set; }
        public DbSet<TimeOffAllowance> TimeOffAllowances { get; set; }
        public DbSet<TimeOffRequest> TimeOffRequests { get; set; }
        public DbSet<UserPushSubscription> PushSubscriptions { get; set; }
        public DbSet<NotificationPreference> NotificationPreferences { get; set; }
        public DbSet<AppInstallation> AppInstallations { get; set; }
        public DbSet<ShiftClaim> ShiftClaims { get; set; }
        public DbSet<LocationSchedulingSettings> LocationSchedulingSettings { get; set; }
        public DbSet<MusicSchedule> MusicSchedules { get; set; }
        public DbSet<MusicDaypart> MusicDayparts { get; set; }
        public DbSet<LocationOpeningHours> LocationOpeningHours { get; set; }
        public DbSet<LaserGun> LaserGuns { get; set; }
        public DbSet<AudioClip> AudioClips { get; set; }
        public DbSet<AudioClipPlay> AudioClipPlays { get; set; }
        public DbSet<AudioClipSchedule> AudioClipSchedules { get; set; }
        public DbSet<VoicePreset> VoicePresets { get; set; }
        public DbSet<PartyBooking> PartyBookings { get; set; }
        public DbSet<PartyDayStep> PartyDaySteps { get; set; }
        public DbSet<PartyParentLink> PartyParentLinks { get; set; }
        public DbSet<PartyLocationSettings> PartyLocationSettings { get; set; }
        public DbSet<PartyMenuItem> PartyMenuItems { get; set; }
        public DbSet<PartyRoom> PartyRooms { get; set; }
        public DbSet<PartyRoomRule> PartyRoomRules { get; set; }
        public DbSet<PartyDocumentTemplate> PartyDocumentTemplates { get; set; }
        public DbSet<BookingImportSettings> BookingImportSettings { get; set; }
        public DbSet<BookingImportRun> BookingImportRuns { get; set; }
        public DbSet<BookingImportPartyType> BookingImportPartyTypes { get; set; }
        public DbSet<PartyBookingRequest> PartyBookingRequests { get; set; }
        public DbSet<BookedSession> BookedSessions { get; set; }
        public DbSet<ChatConversation> ChatConversations { get; set; }
        public DbSet<ChatMember> ChatMembers { get; set; }
        public DbSet<ChatMessage> ChatMessages { get; set; }
        public DbSet<ChatBlock> ChatBlocks { get; set; }
        public DbSet<ChatReport> ChatReports { get; set; }
        public DbSet<ChatSuspension> ChatSuspensions { get; set; }
        public DbSet<UserFeedback> UserFeedback { get; set; }

        // Connection string used only when the context is created without configured options -
        // i.e. by design-time tooling (dotnet ef migrations/database update). It reads
        // ConnectionStrings__DefaultConnection from the environment and otherwise falls back to
        // the local Docker Postgres from docker-compose.yml. It must never contain a real/remote
        // password; runtime connections are configured via DI in the host's Program.cs instead.
        private const string LocalDesignTimeConnectionString =
            "Host=localhost;Port=5432;Database=lanyarddb;Username=lanyard_dev;Password=lanyard_dev_password";

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured)
            {
                string connectionString =
                    Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
                    ?? LocalDesignTimeConnectionString;

                optionsBuilder.UseNpgsql(
                    connectionString,
                    b => b.MigrationsAssembly("Lanyard.Infrastructure"));
            }

            optionsBuilder.ConfigureWarnings(warnings =>
            {
                warnings.Ignore(RelationalEventId.PendingModelChangesWarning);
            });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // Identity schema v3 (IdentityOptions.Stores.SchemaVersion in Program.cs) adds the
            // AspNetUserPasskeys table. Identity reads that version from the application service
            // provider, so a context built straight from bare DbContextOptions - as some unit tests
            // do - gets the v1 model with no passkey table; the app's own factories always carry it.
            //
            // Schema v2 (which v3 builds on) also caps a few existing Identity columns at 128/256
            // characters. This database was created on v1 where they're unbounded text; keep them
            // that way so moving to v3 only adds the passkey table and never narrows a column.
            modelBuilder.Entity<UserProfile>().Property(x => x.PhoneNumber).Metadata.SetMaxLength(null);
            modelBuilder.Entity<IdentityUserLogin<string>>().Property(x => x.LoginProvider).Metadata.SetMaxLength(null);
            modelBuilder.Entity<IdentityUserLogin<string>>().Property(x => x.ProviderKey).Metadata.SetMaxLength(null);
            modelBuilder.Entity<IdentityUserToken<string>>().Property(x => x.LoginProvider).Metadata.SetMaxLength(null);
            modelBuilder.Entity<IdentityUserToken<string>>().Property(x => x.Name).Metadata.SetMaxLength(null);

            // One row per kiosk, keyed by the kiosk itself: the latest heartbeat overwrites it.
            modelBuilder.Entity<ClientHealthSnapshot>(entity =>
            {
                entity.HasKey(x => x.ClientId);
                entity.HasOne(x => x.Client)
                    .WithOne()
                    .HasForeignKey<ClientHealthSnapshot>(x => x.ClientId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.Property(x => x.ClientVersion).HasMaxLength(ClientVersionFormat.MaxLength);
            });

            modelBuilder.Entity<ClientCredential>(entity =>
            {
                entity.HasOne(x => x.Client)
                    .WithMany(x => x.Credentials)
                    .HasForeignKey(x => x.ClientId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(x => new { x.ClientId, x.IsActive });
            });

            modelBuilder.Entity<ClientEnrolmentRequest>(entity =>
            {
                entity.HasIndex(x => new { x.PairingCodeHash, x.Status });
                entity.HasIndex(x => x.ClientId);
            });

            modelBuilder.Entity<ClientSelfTestRun>(entity =>
            {
                // A kiosk's self-test history goes with the kiosk.
                entity.HasOne(x => x.Client)
                    .WithMany()
                    .HasForeignKey(x => x.ClientId)
                    .OnDelete(DeleteBehavior.Cascade);

                // Cleared by GDPR erasure (GdprService), like AudioClipPlay.TriggeredByUserId.
                entity.HasOne(x => x.RequestedByUser)
                    .WithMany()
                    .HasForeignKey(x => x.RequestedByUserId);

                entity.HasIndex(x => new { x.ClientId, x.RequestedAtUtc });

                // The retention sweep deletes by age across every kiosk.
                entity.HasIndex(x => x.RequestedAtUtc);

                entity.HasMany(x => x.Checks)
                    .WithOne(x => x.Run)
                    .HasForeignKey(x => x.RunId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Existing kiosks and screens get the same defaults as new ones, all of them "no sign-in".
            modelBuilder.Entity<Client>().Property(x => x.SignInWithPin).HasDefaultValue(true).HasSentinel(true);
            modelBuilder.Entity<Client>().Property(x => x.SignInIdleMinutes).HasDefaultValue(2).HasSentinel(2);
            modelBuilder.Entity<Client>().Property(x => x.NightlyTestAfterRestart).HasDefaultValue(true).HasSentinel(true);
            modelBuilder.Entity<Client>().Property(x => x.NightlyTestTime).HasDefaultValue(new TimeOnly(4, 30)).HasSentinel(new TimeOnly(4, 30));
            modelBuilder.Entity<ClientProjectionSettings>().Property(x => x.HasInput).HasDefaultValue(true).HasSentinel(true);

            modelBuilder.Entity<KioskSignIn>(entity =>
            {
                entity.HasOne(x => x.Client)
                    .WithMany()
                    .HasForeignKey(x => x.ClientId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(x => x.User)
                    .WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                // One person at a time on a screen, whatever two sign-ins at once do.
                entity.HasIndex(x => new { x.ClientId, x.DisplayIndex })
                    .IsUnique()
                    .HasFilter("\"EndedAtUtc\" IS NULL");

                entity.HasIndex(x => new { x.ClientId, x.StartedAtUtc });

                // The retention sweep deletes by age across every kiosk.
                entity.HasIndex(x => x.StartedAtUtc);
            });

            modelBuilder.Entity<KioskActivity>(entity =>
            {
                entity.Property(x => x.What).HasMaxLength(KioskActivity.WhatMaxLength);
                entity.HasOne(x => x.Client).WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.KioskSignIn).WithMany().HasForeignKey(x => x.KioskSignInId).OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(x => new { x.ClientId, x.AtUtc });
                entity.HasIndex(x => x.AtUtc);
            });

            modelBuilder.Entity<KioskEvent>(entity =>
            {
                entity.HasOne(x => x.Client).WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(x => new { x.ClientId, x.AtUtc });

                // The retention sweep deletes by age across every kiosk.
                entity.HasIndex(x => x.AtUtc);
            });

            modelBuilder.Entity<OperationsAlert>(entity =>
            {
                // At most one unresolved alert per problem in a company: raising it again refreshes
                // that row, and two sweeps racing to insert it can't both win. Resolved rows are
                // history and may repeat the key.
                entity.HasIndex(x => new { x.CompanyId, x.DedupKey })
                    .IsUnique()
                    .HasFilter($"\"Status\" <> {(int)OperationsAlertStatus.Resolved}");

                // The page and widget read a company's unresolved alerts, narrowed by location.
                entity.HasIndex(x => new { x.CompanyId, x.Status, x.LocationId });

                // The retention sweep deletes resolved alerts by age across every company.
                entity.HasIndex(x => x.ResolvedAtUtc);

                entity.HasOne(x => x.Location)
                    .WithMany()
                    .HasForeignKey(x => x.LocationId)
                    .OnDelete(DeleteBehavior.Restrict);

                // GdprService deletes the alerts about a person and moves their name off the
                // acknowledged/resolved columns before the user row goes.
                entity.HasOne(x => x.SubjectUser).WithMany().HasForeignKey(x => x.SubjectUserId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.AcknowledgedByUser).WithMany().HasForeignKey(x => x.AcknowledgedByUserId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.ResolvedByUser).WithMany().HasForeignKey(x => x.ResolvedByUserId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<DashboardWidget>()
                .HasDiscriminator(x => x.Type)
                .HasValue<DashboardWidget>(WidgetType.Unknown)
                .HasValue<DigitalClockWidget>(WidgetType.DigitalClock)
                .HasValue<ClientZoneLaserGameStatusWidget>(WidgetType.ClientZoneLaserGameStatus)
                .HasValue<ClientZoneLaserScoreboardWidget>(WidgetType.ClientZoneLaserScoreboard)
                .HasValue<ButtonWidget>(WidgetType.Button)
                .HasValue<TextAreaWidget>(WidgetType.TextArea)
                .HasValue<MusicPlaylistSelectorWidget>(WidgetType.MusicPlaylistSelector)
                .HasValue<MusicTimelineWidget>(WidgetType.MusicTimeline)
                .HasValue<AutomationRuleStatusWidget>(WidgetType.AutomationRuleStatus)
                .HasValue<KioskHealthWidget>(WidgetType.KioskHealth)
                .HasValue<OperationsAlertsWidget>(WidgetType.OperationsAlerts)
                .HasValue<ChecklistsTodayWidget>(WidgetType.ChecklistsToday)
                .HasValue<ChecklistCardWidget>(WidgetType.Checklist)
                .HasValue<HallOfFameWidget>(WidgetType.HallOfFame)
                .HasValue<MyTrainingWidget>(WidgetType.MyTraining)
                .HasValue<GreetingWidget>(WidgetType.Greeting)
                .HasValue<AnnouncementsWidget>(WidgetType.Announcements)
                .HasValue<ProjectionStatusWidget>(WidgetType.ProjectionStatus)
                .HasValue<MyShiftsWidget>(WidgetType.MyShifts)
                .HasValue<WhoIsOnTodayWidget>(WidgetType.WhoIsOnToday)
                .HasValue<PendingTimeOffWidget>(WidgetType.PendingTimeOff)
                .HasValue<ComplianceSummaryWidget>(WidgetType.ComplianceSummary)
                .HasValue<DemandStaffingWidget>(WidgetType.DemandStaffing)
                .HasValue<WhatsOnTodayWidget>(WidgetType.WhatsOnToday)
                .HasValue<LiveCaptureWidget>(WidgetType.LiveCapture)
                .HasValue<MusicUpNextWidget>(WidgetType.MusicUpNext)
                .HasValue<MusicSongSearchWidget>(WidgetType.MusicSongSearch)
                .HasValue<AudioClipSoundboardWidget>(WidgetType.AudioClipSoundboard)
                .HasValue<MusicKiosksOverviewWidget>(WidgetType.MusicKiosksOverview)
                .HasValue<MusicScheduleTodayWidget>(WidgetType.MusicScheduleToday)
                .HasValue<MusicBeatPulseWidget>(WidgetType.MusicBeatPulse)
                .HasValue<LaserArenaScreenWidget>(WidgetType.LaserArenaScreen)
                .HasValue<PartyDayWidget>(WidgetType.PartyDay)
                .HasValue<LightingScenesWidget>(WidgetType.LightingScenes);

            // Sibling widget types share a ClientId property in the TPH table; pin the
            // column names so EF's automatic uniquification cannot rename existing columns.
            modelBuilder.Entity<ClientZoneLaserScoreboardWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("ClientId");

            modelBuilder.Entity<ClientZoneLaserGameStatusWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("ClientZoneLaserGameStatusWidget_ClientId");

            modelBuilder.Entity<ButtonWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("ButtonWidget_ClientId");

            modelBuilder.Entity<ButtonWidget>()
                .Property(x => x.DmxSceneId)
                .HasColumnName("ButtonWidget_DmxSceneId");

            modelBuilder.Entity<ButtonWidget>()
                .Property(x => x.MomentarySeconds)
                .HasColumnName("ButtonWidget_MomentarySeconds");

            modelBuilder.Entity<ButtonWidget>()
                .Property(x => x.AutomationRuleId)
                .HasColumnName("ButtonWidget_AutomationRuleId");

            modelBuilder.Entity<MusicPlaylistSelectorWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("MusicPlaylistSelectorWidget_ClientId");

            modelBuilder.Entity<MusicTimelineWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("MusicTimelineWidget_ClientId");

            modelBuilder.Entity<HallOfFameWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("HallOfFameWidget_ClientId");

            // Same hazard as ClientId above, but for MaxItems: MyTrainingWidget got there first
            // and owns the plain column name, so pin both. Left unpinned, EF uniquifies them and
            // the generated migration renames the existing column out from under stored data.
            modelBuilder.Entity<MyTrainingWidget>()
                .Property(x => x.MaxItems)
                .HasColumnName("MaxItems");

            modelBuilder.Entity<AnnouncementsWidget>()
                .Property(x => x.MaxItems)
                .HasColumnName("AnnouncementsWidget_MaxItems");

            modelBuilder.Entity<AnnouncementsWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("AnnouncementsWidget_LocationId");

            // The scheduling widgets share names with siblings too (MaxItems above; LocationId is
            // new but pinned up front for the same reason), so each gets its own column.
            modelBuilder.Entity<MyShiftsWidget>()
                .Property(x => x.MaxItems)
                .HasColumnName("MyShiftsWidget_MaxItems");

            modelBuilder.Entity<PendingTimeOffWidget>()
                .Property(x => x.MaxItems)
                .HasColumnName("PendingTimeOffWidget_MaxItems");

            modelBuilder.Entity<WhoIsOnTodayWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("WhoIsOnTodayWidget_LocationId");

            // Shares MaxItems and LocationId with the widgets above, so pinned the same way.
            modelBuilder.Entity<ComplianceSummaryWidget>()
                .Property(x => x.MaxItems)
                .HasColumnName("ComplianceSummaryWidget_MaxItems");

            modelBuilder.Entity<ComplianceSummaryWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("ComplianceSummaryWidget_LocationId");

            modelBuilder.Entity<ComplianceSummaryWidget>()
                .Property(x => x.ExpiryWindowDays)
                .HasColumnName("ComplianceSummaryWidget_ExpiryWindowDays");

            // LocationId is shared with the widgets above, so pinned the same way.
            modelBuilder.Entity<DemandStaffingWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("DemandStaffingWidget_LocationId");

            modelBuilder.Entity<DemandStaffingWidget>()
                .Property(x => x.RangeDays)
                .HasColumnName("DemandStaffingWidget_RangeDays");

            modelBuilder.Entity<LiveCaptureWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("LiveCaptureWidget_ClientId");

            modelBuilder.Entity<LiveCaptureWidget>()
                .Property(x => x.DeviceName)
                .HasColumnName("LiveCaptureWidget_DeviceName");

            modelBuilder.Entity<LiveCaptureWidget>()
                .Property(x => x.EnableAudio)
                .HasColumnName("LiveCaptureWidget_EnableAudio");

            modelBuilder.Entity<LiveCaptureWidget>()
                .Property(x => x.FillTile)
                .HasColumnName("LiveCaptureWidget_FillTile");

            modelBuilder.Entity<MusicUpNextWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("MusicUpNextWidget_ClientId");

            modelBuilder.Entity<MusicUpNextWidget>()
                .Property(x => x.MaxItems)
                .HasColumnName("MusicUpNextWidget_MaxItems");

            modelBuilder.Entity<MusicUpNextWidget>()
                .Property(x => x.ShowPendingPlaylist)
                .HasColumnName("MusicUpNextWidget_ShowPendingPlaylist");

            modelBuilder.Entity<MusicSongSearchWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("MusicSongSearchWidget_ClientId");

            modelBuilder.Entity<MusicSongSearchWidget>()
                .Property(x => x.PlaylistId)
                .HasColumnName("MusicSongSearchWidget_PlaylistId");

            modelBuilder.Entity<MusicSongSearchWidget>()
                .Property(x => x.AllowOnKioskScreens)
                .HasColumnName("MusicSongSearchWidget_AllowOnKioskScreens");

            modelBuilder.Entity<AudioClipSoundboardWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("AudioClipSoundboardWidget_ClientId");

            modelBuilder.Entity<AudioClipSoundboardWidget>()
                .Property(x => x.PlayOnScreenKiosk)
                .HasColumnName("AudioClipSoundboardWidget_PlayOnScreenKiosk");

            modelBuilder.Entity<AudioClipSoundboardWidget>()
                .Property(x => x.ClipIds)
                .HasColumnName("AudioClipSoundboardWidget_ClipIds");

            modelBuilder.Entity<AudioClipSoundboardWidget>()
                .Property(x => x.Columns)
                .HasColumnName("AudioClipSoundboardWidget_Columns");

            modelBuilder.Entity<LightingScenesWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("LightingScenesWidget_ClientId");

            modelBuilder.Entity<LightingScenesWidget>()
                .Property(x => x.SceneIds)
                .HasColumnName("LightingScenesWidget_SceneIds");

            modelBuilder.Entity<LightingScenesWidget>()
                .Property(x => x.Columns)
                .HasColumnName("LightingScenesWidget_Columns");

            modelBuilder.Entity<LightingScenesWidget>()
                .Property(x => x.MomentarySeconds)
                .HasColumnName("LightingScenesWidget_MomentarySeconds");

            modelBuilder.Entity<MusicKiosksOverviewWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("MusicKiosksOverviewWidget_LocationId");

            modelBuilder.Entity<MusicKiosksOverviewWidget>()
                .Property(x => x.ShowMasterButtons)
                .HasColumnName("MusicKiosksOverviewWidget_ShowMasterButtons");

            modelBuilder.Entity<MusicKiosksOverviewWidget>()
                .Property(x => x.ShowVolume)
                .HasColumnName("MusicKiosksOverviewWidget_ShowVolume");

            modelBuilder.Entity<MusicScheduleTodayWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("MusicScheduleTodayWidget_LocationId");

            modelBuilder.Entity<MusicBeatPulseWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("MusicBeatPulseWidget_ClientId");

            modelBuilder.Entity<MusicBeatPulseWidget>()
                .Property(x => x.Style)
                .HasColumnName("MusicBeatPulseWidget_Style");

            modelBuilder.Entity<MusicBeatPulseWidget>()
                .Property(x => x.ShowBpm)
                .HasColumnName("MusicBeatPulseWidget_ShowBpm");

            modelBuilder.Entity<LaserArenaScreenWidget>()
                .Property(x => x.ClientId)
                .HasColumnName("LaserArenaScreenWidget_ClientId");

            modelBuilder.Entity<LaserArenaScreenWidget>()
                .Property(x => x.Period)
                .HasColumnName("LaserArenaScreenWidget_Period");

            modelBuilder.Entity<LaserArenaScreenWidget>()
                .Property(x => x.ShowParties)
                .HasColumnName("LaserArenaScreenWidget_ShowParties");

            modelBuilder.Entity<PartyDayWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("PartyDayWidget_LocationId");

            modelBuilder.Entity<PartyDayWidget>()
                .Property(x => x.ShowTimeline)
                .HasColumnName("PartyDayWidget_ShowTimeline");

            modelBuilder.Entity<PartyDayWidget>()
                .Property(x => x.ShowNames)
                .HasColumnName("PartyDayWidget_ShowNames");

            modelBuilder.Entity<PartyDayWidget>()
                .Property(x => x.ShowAllergies)
                .HasColumnName("PartyDayWidget_ShowAllergies");

            modelBuilder.Entity<WhatsOnTodayWidget>()
                .Property(x => x.LocationId)
                .HasColumnName("WhatsOnTodayWidget_LocationId");

            modelBuilder.Entity<WhatsOnTodayWidget>()
                .Property(x => x.MaxItems)
                .HasColumnName("WhatsOnTodayWidget_MaxItems");

            modelBuilder.Entity<WhatsOnTodayWidget>()
                .Property(x => x.ShowNames)
                .HasColumnName("WhatsOnTodayWidget_ShowNames");

            // A song may be backed by an uploaded file. When that file row is hard-deleted,
            // null the link rather than cascade-deleting the song (it is soft-deleted instead).
            modelBuilder.Entity<Song>()
                .HasOne(s => s.FileMetadata)
                .WithMany()
                .HasForeignKey(s => s.FileMetadataId)
                .OnDelete(DeleteBehavior.SetNull);

            // RecordSectionTransitionAsync finds-or-creates by (AssignmentId, SectionId) -
            // this backstops that against a double-fired write creating a duplicate row.
            modelBuilder.Entity<CourseSectionProgress>()
                .HasIndex(x => new { x.AssignmentId, x.SectionId })
                .IsUnique();

            modelBuilder.Entity<Location>()
                .HasIndex(x => new { x.CompanyId, x.Name })
                .IsUnique();

            modelBuilder.Entity<UserLocationMembership>()
                .HasIndex(x => new { x.UserId, x.LocationId })
                .IsUnique();

            // A company may point at an uploaded file as its logo. When that file row is
            // hard-deleted, null the link rather than cascade-deleting the company (companies
            // are soft-deleted via IsActive instead).
            modelBuilder.Entity<Company>()
                .HasOne(x => x.LogoFile)
                .WithMany()
                .HasForeignKey(x => x.LogoFileId)
                .OnDelete(DeleteBehavior.SetNull);

            // Same reasoning as LogoFile above, for the optional login background image.
            modelBuilder.Entity<Company>()
                .HasOne(x => x.BackgroundImageFile)
                .WithMany()
                .HasForeignKey(x => x.BackgroundImageFileId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<UserErasureRecord>()
                .HasIndex(x => x.ErasedAtUtc);

            // The Hall of Fame always queries a time window, either venue-wide or for one kiosk.
            // Both indexes exist because those are the two shapes GameResultService issues.
            modelBuilder.Entity<GameResult>()
                .HasIndex(x => x.PlayedAtUtc);

            modelBuilder.Entity<GameResult>()
                .HasIndex(x => new { x.ClientId, x.PlayedAtUtc });

            // How a player's phone finds a game.
            modelBuilder.Entity<GameResult>()
                .HasIndex(x => x.ShareToken)
                .IsUnique();

            modelBuilder.Entity<GameResult>()
                .Property(x => x.ShareToken)
                .HasMaxLength(32);

            // The Clients page lists a company's recordings newest first.
            modelBuilder.Entity<PacketRecording>()
                .HasIndex(x => new { x.CompanyId, x.RecordedAtUtc });

            // Emptying File Manager's recycle bin deletes the file for good; the recording goes with it.
            modelBuilder.Entity<PacketRecording>()
                .HasOne(x => x.File)
                .WithMany()
                .HasForeignKey(x => x.FileId)
                .OnDelete(DeleteBehavior.Cascade);

            // Mirrors Location's (CompanyId, Name) uniqueness below - a company shouldn't end up
            // with two document types of the same name via a race in the admin catalog UI.
            modelBuilder.Entity<StaffDocumentType>()
                .HasIndex(x => new { x.CompanyId, x.Name })
                .IsUnique();

            // One company-wide row (LocationId IS NULL) plus at most one row per location
            // override. A single unique index on (CompanyId, LocationId) can't express this -
            // Postgres treats every NULL as distinct, so it would happily allow several
            // company-wide rows for the same company. Two partial indexes instead: one enforces
            // "at most one company-wide row per company", the other "at most one row per
            // CompanyId+LocationId pair" for the location-specific rows.
            modelBuilder.Entity<CompanyOnboardingSettings>()
                .HasIndex(x => x.CompanyId)
                .IsUnique()
                .HasFilter("\"LocationId\" IS NULL");

            modelBuilder.Entity<CompanyOnboardingSettings>()
                .HasIndex(x => new { x.CompanyId, x.LocationId })
                .IsUnique()
                .HasFilter("\"LocationId\" IS NOT NULL");

            // Files browses one folder at a time, and the bin and the purge sweep look for
            // inactive rows. Names aren't unique in the database (older rows already have
            // duplicates); FileNameRules keeps new names unique per folder instead.
            modelBuilder.Entity<FileMetadata>()
                .HasIndex(x => new { x.CompanyId, x.FolderId, x.IsActive });

            modelBuilder.Entity<Folder>()
                .HasIndex(x => new { x.CompanyId, x.ParentFolderId, x.IsActive });

            // FileMetadata is shared across unrelated features (folders, logos, video devices,
            // staff documents, onboarding attachments). The default convention-based FK behavior
            // for a required reference is Cascade, which would let deleting a file from the
            // general File Manager silently take a StaffDocument or a company's onboarding
            // attachment down with it. Restrict instead: FileService.DeleteFileAsync surfaces a
            // clear "file is in use" failure rather than an invisible cross-feature side effect.
            modelBuilder.Entity<StaffDocument>()
                .HasOne(x => x.FileMetadata)
                .WithMany()
                .HasForeignKey(x => x.FileMetadataId)
                .OnDelete(DeleteBehavior.Restrict);

            // Restrict: clips are only ever soft-deleted, and a file still behind one mustn't vanish.
            modelBuilder.Entity<AudioClip>()
                .HasOne(x => x.FileMetadata)
                .WithMany()
                .HasForeignKey(x => x.FileMetadataId)
                .OnDelete(DeleteBehavior.Restrict);

            // A preset in use can't be deleted (VoicePresetService checks first), and presets are
            // only ever soft-deleted, so this never cascades.
            modelBuilder.Entity<AudioClip>()
                .HasOne(x => x.VoicePreset)
                .WithMany()
                .HasForeignKey(x => x.VoicePresetId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<VoicePreset>(entity =>
            {
                entity.HasOne(x => x.Location).WithMany().HasForeignKey(x => x.LocationId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.CreatedByUser).WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.SetNull);
                entity.Property(x => x.EffectsJson).HasDefaultValue("[]");
            });

            modelBuilder.Entity<AudioClipPlay>(entity =>
            {
                entity.HasOne(x => x.AudioClip)
                    .WithMany()
                    .HasForeignKey(x => x.AudioClipId)
                    .OnDelete(DeleteBehavior.Restrict);

                // A kiosk's play history goes with the kiosk.
                entity.HasOne(x => x.Client)
                    .WithMany()
                    .HasForeignKey(x => x.ClientId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => new { x.ClientId, x.RequestedAtUtc });

                // Schedules are only soft-deleted, so the link never needs to cascade.
                entity.HasOne(x => x.AudioClipSchedule)
                    .WithMany()
                    .HasForeignKey(x => x.AudioClipScheduleId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<AudioClipSchedule>()
                .HasOne(x => x.AudioClip)
                .WithMany()
                .HasForeignKey(x => x.AudioClipId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<CompanyOnboardingStandingAttachment>()
                .HasOne(x => x.FileMetadata)
                .WithMany()
                .HasForeignKey(x => x.FileMetadataId)
                .OnDelete(DeleteBehavior.Restrict);

            // At most one switch per feature per location. Cascade: a location's switches mean
            // nothing without it.
            modelBuilder.Entity<LocationFeatureSetting>()
                .HasIndex(x => new { x.LocationId, x.Feature })
                .IsUnique();

            modelBuilder.Entity<LocationFeatureSetting>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Cascade);

            // Staff scheduling. Same (CompanyId, Name) uniqueness as StaffDocumentType.
            modelBuilder.Entity<StaffPosition>()
                .HasIndex(x => new { x.CompanyId, x.Name })
                .IsUnique();

            modelBuilder.Entity<UserPosition>()
                .HasIndex(x => new { x.UserId, x.StaffPositionId })
                .IsUnique();

            modelBuilder.Entity<StaffPositionRequiredCourse>()
                .HasIndex(x => new { x.StaffPositionId, x.CourseId })
                .IsUnique();

            modelBuilder.Entity<StaffPositionRequiredCourse>()
                .HasOne(x => x.StaffPosition)
                .WithMany(x => x.RequiredCourses)
                .HasForeignKey(x => x.StaffPositionId)
                .OnDelete(DeleteBehavior.Cascade);

            // Courses are only ever deactivated, so a requirement never needs to follow a deleted one.
            modelBuilder.Entity<StaffPositionRequiredCourse>()
                .HasOne(x => x.Course)
                .WithMany()
                .HasForeignKey(x => x.CourseId)
                .OnDelete(DeleteBehavior.Restrict);

            // "Exactly one primary position per user" is what the tier resolution relies on;
            // enforce it in the database rather than trusting every writer to keep it.
            modelBuilder.Entity<UserPosition>()
                .HasIndex(x => x.UserId)
                .IsUnique()
                .HasFilter("\"IsPrimary\"");

            // ContractRequirement holds three tiers in one table, distinguished by which of
            // StaffPositionId / UserId is set. As with CompanyOnboardingSettings, Postgres
            // treats every NULL as distinct so one composite unique index can't express "one
            // company-default row per company" - three partial indexes, one per tier, do.
            modelBuilder.Entity<ContractRequirement>()
                .HasIndex(x => x.CompanyId)
                .IsUnique()
                .HasFilter("\"StaffPositionId\" IS NULL AND \"UserId\" IS NULL");

            modelBuilder.Entity<ContractRequirement>()
                .HasIndex(x => x.StaffPositionId)
                .IsUnique()
                .HasFilter("\"StaffPositionId\" IS NOT NULL");

            modelBuilder.Entity<ContractRequirement>()
                .HasIndex(x => new { x.CompanyId, x.UserId })
                .IsUnique()
                .HasFilter("\"UserId\" IS NOT NULL");

            modelBuilder.Entity<UserClockInPin>()
                .HasIndex(x => x.UserId)
                .IsUnique();

            // The person's own record (like their leave requests), so it goes with the account.
            modelBuilder.Entity<StaffAvailability>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<StaffAvailability>()
                .HasIndex(x => new { x.UserId, x.DayOfWeek });

            modelBuilder.Entity<StaffWorkPreference>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<StaffWorkPreference>()
                .HasIndex(x => new { x.CompanyId, x.UserId })
                .IsUnique();

            modelBuilder.Entity<StaffWorkPreference>()
                .Property(x => x.MaxHoursPerWeek)
                .HasPrecision(5, 2);

            modelBuilder.Entity<YoungWorkerStatus>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<YoungWorkerStatus>()
                .HasIndex(x => new { x.CompanyId, x.UserId })
                .IsUnique();

            // A location's weekly shift templates, read for one location at a time. Slots are part
            // of their template (replaced whenever it's saved); a position in use can only be
            // deactivated, never deleted, so Restrict never actually blocks anything.
            modelBuilder.Entity<ShiftTemplate>()
                .HasIndex(x => new { x.LocationId, x.DayOfWeek });

            // One row per gun: clearing a name turns it off, and naming the gun again reuses it.
            modelBuilder.Entity<LaserGun>()
                .HasIndex(x => new { x.LocationId, x.GunNumber })
                .IsUnique();

            modelBuilder.Entity<LaserGun>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ShiftTemplate>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ShiftTemplate>()
                .HasMany(x => x.Slots)
                .WithOne(x => x.ShiftTemplate)
                .HasForeignKey(x => x.ShiftTemplateId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ShiftTemplateSlot>()
                .HasOne(x => x.StaffPosition)
                .WithMany()
                .HasForeignKey(x => x.StaffPositionId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ShiftTemplateSlot>()
                .HasIndex(x => new { x.ShiftTemplateId, x.StaffPositionId })
                .IsUnique();

            modelBuilder.Entity<ShiftTemplateSlot>()
                .HasMany(x => x.Regulars)
                .WithOne(x => x.ShiftTemplateSlot)
                .HasForeignKey(x => x.ShiftTemplateSlotId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ShiftTemplateSlotRegular>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ShiftTemplateSlotRegular>()
                .HasIndex(x => new { x.ShiftTemplateSlotId, x.UserId })
                .IsUnique();

            // A location's holidays and closed days, read for one location and a date range.
            modelBuilder.Entity<RotaHoliday>()
                .HasIndex(x => new { x.LocationId, x.StartDate });

            modelBuilder.Entity<RotaHoliday>()
                .Property(x => x.Name)
                .HasMaxLength(RotaHolidayRules.MaxNameLength);

            modelBuilder.Entity<RotaHoliday>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            // Location checklists. A checklist and its tasks are configuration, archived rather than
            // deleted. A run is one checklist on one venue day (made once, so the unique index makes
            // two people opening it at the same moment share a run); its items are the tasks copied
            // as they were, and its completions are the ticks, at most one live tick per item.
            modelBuilder.Entity<Checklist>(entity =>
            {
                entity.HasIndex(x => new { x.LocationId, x.IsActive });
                entity.Property(x => x.Name).HasMaxLength(ChecklistRules.MaxNameLength);
                entity.Property(x => x.Description).HasMaxLength(ChecklistRules.MaxDescriptionLength);
                entity.HasOne(x => x.Location).WithMany().HasForeignKey(x => x.LocationId).OnDelete(DeleteBehavior.Restrict);

                // A position in use can only be archived, never deleted, so Restrict never blocks.
                entity.HasOne(x => x.StaffPosition).WithMany().HasForeignKey(x => x.StaffPositionId).OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Tasks).WithOne(x => x.Checklist).HasForeignKey(x => x.ChecklistId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ChecklistTask>(entity =>
            {
                entity.HasIndex(x => new { x.ChecklistId, x.SortOrder });
                entity.Property(x => x.Title).HasMaxLength(ChecklistRules.MaxTaskTitleLength);
                entity.Property(x => x.Detail).HasMaxLength(ChecklistRules.MaxTaskDetailLength);
                entity.Property(x => x.Unit).HasMaxLength(ChecklistRules.MaxUnitLength);
                entity.Property(x => x.MinReading).HasPrecision(9, 2);
                entity.Property(x => x.MaxReading).HasPrecision(9, 2);
            });

            modelBuilder.Entity<ChecklistRun>(entity =>
            {
                entity.HasIndex(x => new { x.ChecklistId, x.VenueDate }).IsUnique();

                // Today's board and the history read a location's runs by date.
                entity.HasIndex(x => new { x.LocationId, x.VenueDate });
                entity.Property(x => x.Name).HasMaxLength(ChecklistRules.MaxNameLength);
                entity.HasOne(x => x.Location).WithMany().HasForeignKey(x => x.LocationId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Checklist).WithMany().HasForeignKey(x => x.ChecklistId).OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Items).WithOne(x => x.Run).HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ChecklistRunItem>(entity =>
            {
                entity.Property(x => x.Title).HasMaxLength(ChecklistRules.MaxTaskTitleLength);
                entity.Property(x => x.Detail).HasMaxLength(ChecklistRules.MaxTaskDetailLength);
                entity.Property(x => x.Unit).HasMaxLength(ChecklistRules.MaxUnitLength);
                entity.Property(x => x.MinReading).HasPrecision(9, 2);
                entity.Property(x => x.MaxReading).HasPrecision(9, 2);
                entity.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.SetNull);
                // Restrict, not Cascade: today's untouched run is rebuilt when its checklist changes
                // (ChecklistRunStore.EnsureRunsAsync), and a tick saved in the moment between "untouched"
                // and the rebuild must make the rebuild fail rather than be deleted along with its item.
                entity.HasMany(x => x.Completions).WithOne(x => x.RunItem).HasForeignKey(x => x.RunItemId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<ChecklistCompletion>(entity =>
            {
                // One live tick per task: two people ticking at once can't both win.
                entity.HasIndex(x => x.RunItemId)
                    .IsUnique()
                    .HasFilter("\"IsActive\"");
                entity.Property(x => x.Note).HasMaxLength(ChecklistRules.MaxNoteLength);
                entity.Property(x => x.Reading).HasPrecision(9, 2);

                // ScheduleRetention moves ticks to the deleted-user placeholder before an account
                // goes, so Restrict never actually blocks a deletion.
                entity.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.UndoneByUser).WithMany().HasForeignKey(x => x.UndoneByUserId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.ClockInTerminal).WithMany().HasForeignKey(x => x.ClockInTerminalId).OnDelete(DeleteBehavior.SetNull);
                entity.HasOne(x => x.Client).WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.SetNull);
            });

            // The latest run for a location is what the banner reads.
            modelBuilder.Entity<TemplateSuggestionRun>()
                .HasIndex(x => new { x.LocationId, x.RunUtc });

            modelBuilder.Entity<TemplateSuggestionRun>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            // A party's staff shifts keep their place on the rota if the booking row ever goes.
            modelBuilder.Entity<Shift>()
                .HasOne(x => x.PartyBooking)
                .WithMany()
                .HasForeignKey(x => x.PartyBookingId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<PartyStaffingRule>()
                .HasIndex(x => x.LocationId);

            modelBuilder.Entity<PartyStaffingRule>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PartyStaffingRule>()
                .HasOne(x => x.StaffPosition)
                .WithMany()
                .HasForeignKey(x => x.StaffPositionId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<CompanySchedulingSettings>()
                .HasIndex(x => x.CompanyId)
                .IsUnique();

            // The rota builder reads a location's date window; overlap checks and My Shifts read
            // one person's date window.
            modelBuilder.Entity<Shift>()
                .HasIndex(x => new { x.LocationId, x.StartUtc });

            modelBuilder.Entity<Shift>()
                .HasIndex(x => new { x.UserId, x.StartUtc });

            // Restrict, not the default Cascade: shift history is kept for 6 years
            // (docs/DATA_RETENTION.md), so deleting a user must never silently take it with them.
            // Both delete paths (SecurityService.DeleteUserAsync, GdprService) re-point a user's
            // shifts to the placeholder account first via ScheduleRetention.
            modelBuilder.Entity<Shift>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Shift>()
                .HasOne(x => x.StaffPosition)
                .WithMany()
                .HasForeignKey(x => x.StaffPositionId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<Shift>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PartyBooking>()
                .HasIndex(x => new { x.LocationId, x.StartUtc });

            modelBuilder.Entity<PartyBooking>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            // The host is optional, so a deleted user just leaves the party without a host.
            modelBuilder.Entity<PartyBooking>()
                .HasOne(x => x.PartyHost)
                .WithMany()
                .HasForeignKey(x => x.PartyHostUserId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<PartyBooking>()
                .Property(x => x.TotalPrice)
                .HasPrecision(10, 2);

            modelBuilder.Entity<PartyBooking>()
                .Property(x => x.DepositAmount)
                .HasPrecision(10, 2);

            // One live mark per step: two people pressing the same button at once leave one.
            modelBuilder.Entity<PartyDayStep>()
                .HasIndex(x => new { x.PartyBookingId, x.Day, x.Step })
                .IsUnique()
                .HasFilter("\"IsActive\"");

            modelBuilder.Entity<PartyDayStep>()
                .HasOne(x => x.PartyBooking)
                .WithMany()
                .HasForeignKey(x => x.PartyBookingId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<PartyParentLink>()
                .HasIndex(x => x.PartyBookingId)
                .IsUnique()
                .HasFilter("\"IsActive\"");

            modelBuilder.Entity<PartyParentLink>()
                .HasIndex(x => x.ParentToken)
                .IsUnique();

            modelBuilder.Entity<PartyParentLink>()
                .HasIndex(x => x.InviteToken)
                .IsUnique();

            modelBuilder.Entity<PartyParentLink>()
                .Property(x => x.ParentToken)
                .HasMaxLength(32);

            modelBuilder.Entity<PartyParentLink>()
                .Property(x => x.InviteToken)
                .HasMaxLength(32);

            modelBuilder.Entity<PartyParentLink>()
                .HasOne(x => x.PartyBooking)
                .WithMany()
                .HasForeignKey(x => x.PartyBookingId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<PartyLocationSettings>()
                .HasIndex(x => x.LocationId)
                .IsUnique();

            modelBuilder.Entity<PartyRoomRule>()
                .HasIndex(x => x.LocationId);

            modelBuilder.Entity<PartyRoomRule>()
                .Property(x => x.Words)
                .HasMaxLength(PartyRoomRule.WordsMaxLength);

            modelBuilder.Entity<PartyRoomRule>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            // A re-import matches an existing booking on (location, source, ref), so that pair is
            // unique among imported rows. Hand-entered parties have a null ExternalRef and are
            // exempt via the filtered index.
            modelBuilder.Entity<PartyBooking>()
                .HasIndex(x => new { x.LocationId, x.ExternalSource, x.ExternalRef })
                .IsUnique()
                .HasFilter(null);

            modelBuilder.Entity<BookingImportSettings>()
                .HasIndex(x => x.LocationId)
                .IsUnique();

            modelBuilder.Entity<BookingImportSettings>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<BookingImportPartyType>()
                .HasIndex(x => new { x.LocationId, x.PartyType })
                .IsUnique();

            modelBuilder.Entity<BookingImportPartyType>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            // One row per session, so importing again changes it. Also serves reading a location's days.
            modelBuilder.Entity<BookedSession>()
                .HasIndex(x => new { x.LocationId, x.StartUtc, x.EndUtc, x.Name, x.ExternalSource })
                .IsUnique();

            modelBuilder.Entity<BookedSession>()
                .Property(x => x.Takings)
                .HasPrecision(10, 2);

            modelBuilder.Entity<BookedSession>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PartyBookingRequest>()
                .HasKey(x => x.PartyBookingId);

            modelBuilder.Entity<PartyBookingRequest>()
                .Property(x => x.Text)
                .HasMaxLength(PartyBookingRequest.MaxLength);

            modelBuilder.Entity<PartyBookingRequest>()
                .HasOne(x => x.PartyBooking)
                .WithOne()
                .HasForeignKey<PartyBookingRequest>(x => x.PartyBookingId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<BookingImportRun>()
                .HasIndex(x => new { x.LocationId, x.StartedAtUtc });

            // The retention sweep deletes by age across every location.
            modelBuilder.Entity<BookingImportRun>()
                .HasIndex(x => x.StartedAtUtc);

            modelBuilder.Entity<BookingImportRun>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PartyMenuItem>()
                .HasIndex(x => new { x.LocationId, x.Kind, x.SortOrder });

            modelBuilder.Entity<PartyRoom>()
                .HasIndex(x => new { x.LocationId, x.SortOrder });

            modelBuilder.Entity<PartyRoom>()
                .Property(x => x.Name)
                .HasMaxLength(100);

            modelBuilder.Entity<PartyRoom>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PartyDocumentTemplate>()
                .HasIndex(x => new { x.CompanyId, x.Document })
                .IsUnique();

            modelBuilder.Entity<PartyDocumentTemplate>()
                .Property(x => x.WidthMm)
                .HasPrecision(6, 1);

            modelBuilder.Entity<PartyDocumentTemplate>()
                .Property(x => x.HeightMm)
                .HasPrecision(6, 1);

            modelBuilder.Entity<PartyMenuItem>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            // Terminals are looked up by the hash of the device's cookie token on every page load.
            modelBuilder.Entity<ClockInTerminal>()
                .HasIndex(x => x.DeviceTokenHash)
                .IsUnique();

            modelBuilder.Entity<ClockInTerminal>()
                .HasIndex(x => x.LocationId);

            // An AI agent's key goes with the person or the location it acts at.
            modelBuilder.Entity<AgentAccessKey>(entity =>
            {
                entity.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.Location).WithMany().HasForeignKey(x => x.LocationId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.Company).WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
                entity.HasIndex(x => new { x.UserId, x.IsActive });
            });

            modelBuilder.Entity<AgentOAuthToken>(entity =>
            {
                entity.HasOne(x => x.Key).WithMany().HasForeignKey(x => x.KeyId).OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(x => x.TokenHash).IsUnique();
            });

            // A calendar feed is found by the hash of the token in its URL on every poll.
            modelBuilder.Entity<CalendarFeedToken>()
                .HasIndex(x => x.TokenHash)
                .IsUnique();

            modelBuilder.Entity<CalendarFeedToken>()
                .HasIndex(x => new { x.UserId, x.CompanyId })
                .IsUnique()
                .HasFilter("\"IsActive\"");

            modelBuilder.Entity<CalendarFeedToken>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ClockInTerminal>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<TimeEntry>()
                .HasIndex(x => new { x.UserId, x.ClockInUtc });

            modelBuilder.Entity<TimeEntry>()
                .HasIndex(x => new { x.LocationId, x.ClockInUtc });

            // At most one open entry per person - the database-level guard against two terminals
            // (or a terminal and a phone) clocking the same person in at the same moment.
            modelBuilder.Entity<TimeEntry>()
                .HasIndex(x => x.UserId)
                .IsUnique()
                .HasFilter("\"ClockOutUtc\" IS NULL AND \"IsActive\"");

            // Same retention reasoning as Shift.UserId: timesheets outlive accounts.
            modelBuilder.Entity<TimeEntry>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<TimeEntry>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<TimeEntry>()
                .HasOne(x => x.Shift)
                .WithMany()
                .HasForeignKey(x => x.ShiftId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<TimeEntry>()
                .HasOne(x => x.ClockInTerminal)
                .WithMany()
                .HasForeignKey(x => x.ClockInTerminalId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<TimeOffType>()
                .HasIndex(x => new { x.CompanyId, x.Name })
                .IsUnique();

            // Same three-tier shape as ContractRequirement, per type: one company default, one
            // row per position and one per person, each enforced by its own partial index.
            modelBuilder.Entity<TimeOffAllowance>()
                .HasIndex(x => x.TimeOffTypeId)
                .IsUnique()
                .HasFilter("\"StaffPositionId\" IS NULL AND \"UserId\" IS NULL");

            modelBuilder.Entity<TimeOffAllowance>()
                .HasIndex(x => new { x.TimeOffTypeId, x.StaffPositionId })
                .IsUnique()
                .HasFilter("\"StaffPositionId\" IS NOT NULL");

            modelBuilder.Entity<TimeOffAllowance>()
                .HasIndex(x => new { x.TimeOffTypeId, x.UserId })
                .IsUnique()
                .HasFilter("\"UserId\" IS NOT NULL");

            modelBuilder.Entity<TimeOffAllowance>()
                .HasOne(x => x.TimeOffType)
                .WithMany()
                .HasForeignKey(x => x.TimeOffTypeId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<TimeOffAllowance>()
                .HasOne(x => x.StaffPosition)
                .WithMany()
                .HasForeignKey(x => x.StaffPositionId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<TimeOffAllowance>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            // My Time Off and the balance read one person's requests by date; the manager list
            // reads a location's requests by status.
            modelBuilder.Entity<TimeOffRequest>()
                .HasIndex(x => new { x.UserId, x.StartDate });

            modelBuilder.Entity<TimeOffRequest>()
                .HasIndex(x => new { x.LocationId, x.Status });

            // Cascade, unlike shifts and time entries: a leave request is the person's own record,
            // not payroll history (hours actually worked live in TimeEntries), so it goes when the
            // account does. docs/DATA_RETENTION.md says so.
            modelBuilder.Entity<TimeOffRequest>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            // Types are archived, never deleted, so a request can always name its type.
            modelBuilder.Entity<TimeOffRequest>()
                .HasOne(x => x.TimeOffType)
                .WithMany()
                .HasForeignKey(x => x.TimeOffTypeId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<TimeOffRequest>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            // Notification rows exist only for the person they belong to, so they go with the
            // account (docs/DATA_RETENTION.md).
            modelBuilder.Entity<UserPushSubscription>()
                .HasIndex(x => x.Endpoint)
                .IsUnique();

            modelBuilder.Entity<UserPushSubscription>()
                .HasIndex(x => x.UserId);

            modelBuilder.Entity<UserPushSubscription>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<NotificationPreference>()
                .HasIndex(x => new { x.UserId, x.Topic })
                .IsUnique();

            modelBuilder.Entity<NotificationPreference>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<AppInstallation>()
                .HasIndex(x => new { x.UserId, x.DeviceId })
                .IsUnique();

            modelBuilder.Entity<AppInstallation>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            // Claims are rota history, kept and anonymised with the shifts (ScheduleRetention), so
            // nothing cascades from the user.
            modelBuilder.Entity<ShiftClaim>()
                .HasIndex(x => new { x.ShiftId, x.Status });

            modelBuilder.Entity<ShiftClaim>()
                .HasIndex(x => new { x.UserId, x.Status });

            modelBuilder.Entity<ShiftClaim>()
                .HasOne(x => x.Shift)
                .WithMany()
                .HasForeignKey(x => x.ShiftId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ShiftClaim>()
                .HasOne(x => x.OfferedShift)
                .WithMany()
                .HasForeignKey(x => x.OfferedShiftId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ShiftClaim>()
                .HasOne(x => x.ParentClaim)
                .WithMany()
                .HasForeignKey(x => x.ParentClaimId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ShiftClaim>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<LocationSchedulingSettings>()
                .HasIndex(x => x.LocationId)
                .IsUnique();

            // ---- Music schedule ----
            // Locations are only ever deactivated, never deleted, so these never actually cascade
            // or null out in practice; SetNull just keeps a kiosk from blocking a location's removal.
            modelBuilder.Entity<Client>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<MusicSchedule>()
                .HasIndex(x => x.LocationId)
                .IsUnique();

            modelBuilder.Entity<MusicSchedule>()
                .HasMany(x => x.Dayparts)
                .WithOne(x => x.MusicSchedule)
                .HasForeignKey(x => x.MusicScheduleId)
                .OnDelete(DeleteBehavior.Cascade);

            // Playlists are soft-deleted, so a daypart can outlive its playlist's DeleteDate; the
            // engine and the editor treat that as "playlist missing".
            modelBuilder.Entity<MusicDaypart>()
                .HasOne(x => x.Playlist)
                .WithMany()
                .HasForeignKey(x => x.PlaylistId)
                .OnDelete(DeleteBehavior.Restrict);
            // Read for one location at a time; several windows per day, so not unique.
            modelBuilder.Entity<LocationOpeningHours>()
                .HasIndex(x => new { x.LocationId, x.DayOfWeek });

            // ---- Chat ----
            // One direct conversation per pair of people.
            modelBuilder.Entity<ChatConversation>()
                .HasIndex(x => x.DirectKey)
                .IsUnique()
                .HasFilter("\"DirectKey\" IS NOT NULL");

            modelBuilder.Entity<ChatConversation>()
                .HasIndex(x => new { x.CompanyId, x.LastMessageUtc });

            // One channel per location, and one per company.
            modelBuilder.Entity<ChatConversation>()
                .HasIndex(x => x.LocationId)
                .IsUnique()
                .HasFilter("\"Kind\" = 2");

            modelBuilder.Entity<ChatConversation>()
                .HasIndex(x => x.CompanyId)
                .IsUnique()
                .HasDatabaseName("IX_ChatConversations_CompanyChannel")
                .HasFilter("\"Kind\" = 3");

            modelBuilder.Entity<ChatMessage>()
                .HasIndex(x => new { x.ConversationId, x.IsPinned });

            modelBuilder.Entity<ChatConversation>()
                .HasOne(x => x.Company)
                .WithMany()
                .HasForeignKey(x => x.CompanyId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ChatMember>()
                .HasIndex(x => new { x.ConversationId, x.UserId })
                .IsUnique();

            modelBuilder.Entity<ChatMember>()
                .HasIndex(x => x.UserId);

            modelBuilder.Entity<ChatMember>()
                .HasOne(x => x.Conversation)
                .WithMany()
                .HasForeignKey(x => x.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            // A deleted person simply stops being a member. What they wrote is kept, re-pointed to
            // the placeholder account (ChatRetention), which is why the message and report user
            // keys below are Restrict: that step can't be skipped silently.
            modelBuilder.Entity<ChatMember>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ChatMessage>()
                .HasIndex(x => new { x.ConversationId, x.CreateUtc });

            modelBuilder.Entity<ChatMessage>()
                .HasOne(x => x.Conversation)
                .WithMany()
                .HasForeignKey(x => x.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ChatMessage>()
                .HasOne(x => x.Author)
                .WithMany()
                .HasForeignKey(x => x.AuthorUserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ChatMessage>()
                .HasOne(x => x.ReplyTo)
                .WithMany()
                .HasForeignKey(x => x.ReplyToMessageId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<ChatBlock>()
                .HasIndex(x => new { x.BlockerUserId, x.BlockedUserId })
                .IsUnique();

            modelBuilder.Entity<ChatBlock>()
                .HasOne(x => x.Blocker)
                .WithMany()
                .HasForeignKey(x => x.BlockerUserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ChatBlock>()
                .HasOne(x => x.Blocked)
                .WithMany()
                .HasForeignKey(x => x.BlockedUserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ChatReport>()
                .HasIndex(x => new { x.LocationId, x.Status });

            // The snapshot outlives the message: removing a message keeps its report.
            modelBuilder.Entity<ChatReport>()
                .HasOne(x => x.Message)
                .WithMany()
                .HasForeignKey(x => x.MessageId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ChatReport>()
                .HasOne(x => x.Reporter)
                .WithMany()
                .HasForeignKey(x => x.ReporterUserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ChatReport>()
                .HasOne(x => x.Reported)
                .WithMany()
                .HasForeignKey(x => x.ReportedUserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ChatReport>()
                .HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<ChatSuspension>()
                .HasIndex(x => new { x.UserId, x.CompanyId });

            modelBuilder.Entity<UserFeedback>()
                .HasIndex(x => x.CreatedUtc);

            modelBuilder.Entity<UserFeedback>()
                .HasIndex(x => new { x.UserId, x.CreatedUtc });

            modelBuilder.Entity<UserFeedback>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<ChatSuspension>()
                .HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            // CourseAssignments is filtered by UserId on every home-page load (outstanding
            // training card), the MyTraining widget/page and every bulk-assign duplicate check,
            // and it grows by users x courses x recurrence cycles. Only the CourseId and
            // LocationId foreign keys had indexes.
            modelBuilder.Entity<CourseAssignment>()
                .HasIndex(x => x.UserId);

            // The automation execution log is append-only (one row per rule fire, including
            // retries) and is always read newest-first: the Automation page's recent list and
            // the rule-status widget's "latest execution for this rule". Without these the first
            // is a full sort of the table and the second a scan of the rule's rows.
            // AutomationExecutionRetentionHostedService keeps the table bounded.
            modelBuilder.Entity<AutomationRuleExecution>()
                .HasIndex(x => x.ExecutedAt);

            modelBuilder.Entity<AutomationRuleExecution>()
                .HasIndex(x => new { x.AutomationRuleId, x.ExecutedAt });

            // A party-time rule's run keeps the party's id only (never the child's name). SetNull, so
            // removing a booking never takes the automation history with it. The index serves the
            // engine's "has this rule already fired for this party" reseed after a restart.
            modelBuilder.Entity<AutomationRuleExecution>()
                .HasOne<PartyBooking>()
                .WithMany()
                .HasForeignKey(x => x.PartyBookingId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<AutomationRuleExecution>()
                .HasIndex(x => new { x.AutomationRuleId, x.PartyBookingId });

            modelBuilder.Entity<AutomationRule>()
                .Property(x => x.PartyRoom)
                .HasMaxLength(100);

            // SongAnalysisHostedService sweeps for NotAnalyzed songs every five minutes.
            modelBuilder.Entity<Song>()
                .HasIndex(x => x.BpmAnalysisStatus);

            // The Music page's library search lists a company's active songs by name, a page at a time.
            modelBuilder.Entity<Song>()
                .HasIndex(x => new { x.CompanyId, x.IsActive, x.Name });

            // A playlist's songs are read in order.
            modelBuilder.Entity<PlaylistSongMember>()
                .HasIndex(x => new { x.PlaylistId, x.Position });

            ConfigureDmxFixtureDefinitions(modelBuilder);

            ConfigureCompanyTenancy(modelBuilder);
        }

        // Fixture definition -> mode -> channel -> colour range. Built-ins are seeded here with
        // fixed ids (BuiltInDmxFixtureDefinitions) because the migration points every fixture that
        // predates definitions at one of them.
        private static void ConfigureDmxFixtureDefinitions(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DmxFixtureDefinition>(entity =>
            {
                entity.Property(x => x.Manufacturer).HasMaxLength(100);
                entity.Property(x => x.Model).HasMaxLength(100);
                entity.Property(x => x.OflKey).HasMaxLength(200);
                entity.Property(x => x.OflRevision).HasMaxLength(50);

                entity.HasOne<Company>()
                    .WithMany()
                    .HasForeignKey(x => x.CompanyId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne<UserProfile>()
                    .WithMany()
                    .HasForeignKey(x => x.CreateByUserId)
                    .OnDelete(DeleteBehavior.SetNull);

                // An OFL import is reused per company, keyed by fixture and revision.
                entity.HasIndex(x => new { x.CompanyId, x.OflKey, x.OflRevision });

                entity.HasData(BuiltInDmxFixtureDefinitions.Definitions);
            });

            modelBuilder.Entity<DmxFixtureMode>(entity =>
            {
                entity.Property(x => x.Name).HasMaxLength(100);
                entity.Property(x => x.ShortName).HasMaxLength(50);

                entity.HasOne(x => x.Definition)
                    .WithMany(x => x.Modes)
                    .HasForeignKey(x => x.DefinitionId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasData(BuiltInDmxFixtureDefinitions.Modes);
            });

            modelBuilder.Entity<DmxFixtureModeChannel>(entity =>
            {
                entity.Property(x => x.Label).HasMaxLength(100);

                entity.HasOne(x => x.Mode)
                    .WithMany(x => x.Channels)
                    .HasForeignKey(x => x.ModeId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => new { x.ModeId, x.Offset }).IsUnique();

                entity.HasData(BuiltInDmxFixtureDefinitions.Channels.Select(c => new
                {
                    c.Id,
                    c.ModeId,
                    c.Offset,
                    c.Label,
                    c.Role,
                    c.CoarseOffset,
                    c.FineLevel,
                    c.DefaultValue
                }));
            });

            modelBuilder.Entity<DmxFixtureModeChannelColorRange>(entity =>
            {
                entity.Property(x => x.ColorHex).HasMaxLength(7);

                entity.HasOne(x => x.ModeChannel)
                    .WithMany(x => x.ColorRanges)
                    .HasForeignKey(x => x.ModeChannelId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Restrict: a mode that still has fixtures patched in it can't disappear underneath them.
            modelBuilder.Entity<DmxFixture>()
                .HasOne(x => x.FixtureMode)
                .WithMany()
                .HasForeignKey(x => x.FixtureModeId)
                .OnDelete(DeleteBehavior.Restrict);
        }

        // Every ICompanyOwned root gets a FK to Company and a filter so a signed-in user only ever
        // sees their own company's rows. Children are filtered through their parent navigation
        // so querying e.g. DmxSceneSteps directly can't reach another company's scene either.
        private void ConfigureCompanyTenancy(ModelBuilder modelBuilder)
        {
            MethodInfo applyRootFilter = typeof(ApplicationDbContext)
                .GetMethod(nameof(ApplyCompanyFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;

            foreach (Type clrType in modelBuilder.Model.GetEntityTypes()
                         .Where(x => x.BaseType is null && typeof(ICompanyOwned).IsAssignableFrom(x.ClrType))
                         .Select(x => x.ClrType)
                         .ToList())
            {
                // Tables that already had a Company navigation keep their existing relationship.
                bool hasCompanyForeignKey = modelBuilder.Model.FindEntityType(clrType)!
                    .GetForeignKeys()
                    .Any(fk => fk.Properties.Any(p => p.Name == nameof(ICompanyOwned.CompanyId)));

                if (!hasCompanyForeignKey)
                {
                    modelBuilder.Entity(clrType)
                        .HasOne(typeof(Company))
                        .WithMany()
                        .HasForeignKey(nameof(ICompanyOwned.CompanyId))
                        .OnDelete(DeleteBehavior.Restrict);
                }

                applyRootFilter.MakeGenericMethod(clrType).Invoke(this, [modelBuilder]);
            }

            modelBuilder.Entity<ClientProjectionSettings>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientHealthSnapshot>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientCredential>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientSelfTestCheck>().HasQueryFilter(x => TenantFilterDisabled || x.Run!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientAvailableScreen>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientAvailableVideoDevice>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientAvailableNetworkInterface>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientAvailableDmxDevice>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);

            modelBuilder.Entity<DmxClientOutputState>(entity =>
            {
                entity.HasKey(x => x.ClientId);
                entity.HasOne(x => x.Client).WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
                entity.Property(x => x.GrandMaster).HasDefaultValue((byte)255);
                entity.HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            });
            modelBuilder.Entity<ClientAvailableAudioDevice>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ZoneScoreboardSettings>().HasQueryFilter(x => TenantFilterDisabled || x.Client!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<PlaylistSongMember>().HasQueryFilter(x => TenantFilterDisabled || x.Playlist!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ProjectionProgramStep>().HasQueryFilter(x => TenantFilterDisabled || x.ProjectionProgram!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ProjectionProgramParameterValue>().HasQueryFilter(x => TenantFilterDisabled || x.ProjectionProgramStep!.ProjectionProgram!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ClientProjectionScheduleSlot>(entity =>
            {
                entity.HasOne(x => x.ClientProjectionSettings).WithMany(x => x.ScheduleSlots).HasForeignKey(x => x.ClientProjectionSettingsId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.ProjectionProgram).WithMany().HasForeignKey(x => x.ProjectionProgramId).OnDelete(DeleteBehavior.Restrict);
                entity.HasQueryFilter(x => TenantFilterDisabled || x.ClientProjectionSettings!.Client!.CompanyId == TenantCompanyId);
            });
            modelBuilder.Entity<ShowRevision>(entity =>
            {
                entity.HasOne(x => x.ProjectionProgram).WithMany(x => x.Revisions).HasForeignKey(x => x.ProjectionProgramId).OnDelete(DeleteBehavior.Cascade);
                // One live Draft and one live Published revision per show; superseded ones pile up as history.
                entity.HasIndex(x => new { x.ProjectionProgramId, x.State })
                    .IsUnique()
                    .HasFilter("\"IsActive\" AND \"State\" <> 2");
                entity.HasQueryFilter(x => TenantFilterDisabled || x.ProjectionProgram!.CompanyId == TenantCompanyId);
            });
            modelBuilder.Entity<ShowScene>(entity =>
            {
                entity.HasOne(x => x.ShowRevision).WithMany(x => x.Scenes).HasForeignKey(x => x.ShowRevisionId).OnDelete(DeleteBehavior.Cascade);
                entity.HasQueryFilter(x => TenantFilterDisabled || x.ShowRevision!.ProjectionProgram!.CompanyId == TenantCompanyId);
            });
            modelBuilder.Entity<ShowSceneLayer>(entity =>
            {
                entity.HasOne(x => x.ShowScene).WithMany(x => x.Layers).HasForeignKey(x => x.ShowSceneId).OnDelete(DeleteBehavior.Cascade);
                entity.HasQueryFilter(x => TenantFilterDisabled || x.ShowScene!.ShowRevision!.ProjectionProgram!.CompanyId == TenantCompanyId);
            });
            modelBuilder.Entity<DashboardWidget>().HasQueryFilter(x => TenantFilterDisabled || x.Dashboard!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<AutomationRuleAction>().HasQueryFilter(x => TenantFilterDisabled || x.AutomationRule!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<AutomationRuleCondition>().HasQueryFilter(x => TenantFilterDisabled || x.AutomationRule!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<AutomationRuleExecution>().HasQueryFilter(x => TenantFilterDisabled || x.AutomationRule!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<AutomationRuleActionExecution>().HasQueryFilter(x => TenantFilterDisabled || x.AutomationRuleExecution!.AutomationRule!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<DmxSceneStep>().HasQueryFilter(x => TenantFilterDisabled || x.Scene!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<DmxSceneStepChannelValue>().HasQueryFilter(x => TenantFilterDisabled || x.SceneStep!.Scene!.CompanyId == TenantCompanyId);

            // One value per channel per step. Without it, two saves racing on the same fader
            // could both insert, leaving a step with two values for one channel.
            modelBuilder.Entity<DmxSceneStepChannelValue>()
                .HasIndex(x => new { x.SceneStepId, x.ChannelNumber })
                .IsUnique();

            // Shared-or-owned: built-in definitions (CompanyId null) are visible to everyone, a
            // company's own imports and custom fixtures only to that company.
            modelBuilder.Entity<DmxFixtureDefinition>().HasQueryFilter(x => TenantFilterDisabled || x.CompanyId == null || x.CompanyId == TenantCompanyId);
            modelBuilder.Entity<DmxFixtureMode>().HasQueryFilter(x => TenantFilterDisabled || x.Definition!.CompanyId == null || x.Definition!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<DmxFixtureModeChannel>().HasQueryFilter(x => TenantFilterDisabled || x.Mode!.Definition!.CompanyId == null || x.Mode!.Definition!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<DmxFixtureModeChannelColorRange>().HasQueryFilter(x => TenantFilterDisabled || x.ModeChannel!.Mode!.Definition!.CompanyId == null || x.ModeChannel!.Mode!.Definition!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<GameResultPlayerScore>().HasQueryFilter(x => TenantFilterDisabled || x.GameResult!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<CourseSection>().HasQueryFilter(x => TenantFilterDisabled || x.Course!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<CourseQuestion>().HasQueryFilter(x => TenantFilterDisabled || x.Course!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<CourseQuestionOption>().HasQueryFilter(x => TenantFilterDisabled || x.Question!.Course!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<CourseAssignment>().HasQueryFilter(x => TenantFilterDisabled || x.Course!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<CourseQuizAttempt>().HasQueryFilter(x => TenantFilterDisabled || x.Assignment!.Course!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<CourseQuizAttemptAnswer>().HasQueryFilter(x => TenantFilterDisabled || x.Attempt!.Assignment!.Course!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<CourseSectionProgress>().HasQueryFilter(x => TenantFilterDisabled || x.Assignment!.Course!.CompanyId == TenantCompanyId);

            // Rota, time off and chat were built company/location-aware from the start and check
            // access in their services, but those checks let an Admin through to any location.
            // Filtering here makes "any location" mean any location in their own company. EXISTS
            // rather than a navigation, so the unfiltered (system) path doesn't join Locations.
            modelBuilder.Entity<Shift>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<ClockInTerminal>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<TimeEntry>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<TimeOffRequest>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<PartyLocationSettings>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<PartyMenuItem>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<PartyRoom>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<LocationSchedulingSettings>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<MusicSchedule>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<MusicDaypart>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.MusicSchedule!.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<LocationOpeningHours>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<ChatReport>().HasQueryFilter(x => TenantFilterDisabled || Locations.Any(l => l.Id == x.LocationId && l.CompanyId == TenantCompanyId));
            modelBuilder.Entity<ShiftClaim>().HasQueryFilter(x => TenantFilterDisabled || Shifts.Any(sh => sh.Id == x.ShiftId && Locations.Any(l => l.Id == sh.LocationId && l.CompanyId == TenantCompanyId)));
            modelBuilder.Entity<UserPosition>().HasQueryFilter(x => TenantFilterDisabled || x.StaffPosition!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<StaffPositionRequiredCourse>().HasQueryFilter(x => TenantFilterDisabled || x.StaffPosition!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ShiftTemplateSlot>().HasQueryFilter(x => TenantFilterDisabled || x.ShiftTemplate!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ChecklistTask>().HasQueryFilter(x => TenantFilterDisabled || x.Checklist!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ChecklistRunItem>().HasQueryFilter(x => TenantFilterDisabled || x.Run!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ChecklistCompletion>().HasQueryFilter(x => TenantFilterDisabled || x.RunItem!.Run!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ShiftTemplateSlotRegular>().HasQueryFilter(x => TenantFilterDisabled || x.ShiftTemplateSlot!.ShiftTemplate!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ChatMember>().HasQueryFilter(x => TenantFilterDisabled || x.Conversation!.CompanyId == TenantCompanyId);
            modelBuilder.Entity<ChatMessage>().HasQueryFilter(x => TenantFilterDisabled || x.Conversation!.CompanyId == TenantCompanyId);
        }

        private void ApplyCompanyFilter<T>(ModelBuilder modelBuilder) where T : class, ICompanyOwned
        {
            modelBuilder.Entity<T>().HasQueryFilter(x => TenantFilterDisabled || x.CompanyId == TenantCompanyId);
        }

        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            ApplyTenantToChanges();
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }

        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            ApplyTenantToChanges();
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        // Stamps CompanyId on new company-owned rows so no service has to remember to, and refuses
        // any write that would put a row in (or move a row out of) another company.
        private void ApplyTenantToChanges()
        {
            bool isSystem = TenantFilterDisabled;
            int? tenantCompanyId = _tenant?.CompanyId;

            foreach (Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<ICompanyOwned> entry in ChangeTracker.Entries<ICompanyOwned>())
            {
                switch (entry.State)
                {
                    case EntityState.Added:
                        if (entry.Entity.CompanyId == 0)
                        {
                            if (!isSystem && tenantCompanyId is null)
                            {
                                throw new CrossTenantWriteException($"Cannot create {entry.Metadata.ClrType.Name}: the current user isn't linked to a company.");
                            }

                            // System callers (kiosk auto-registration, background work) predate
                            // tenancy and only ever served Play2Day, so that's the safe default.
                            entry.Entity.CompanyId = tenantCompanyId ?? SeedPlay2DayCompanyId;
                        }
                        else if (!isSystem && entry.Entity.CompanyId != tenantCompanyId)
                        {
                            throw new CrossTenantWriteException($"Cannot create {entry.Metadata.ClrType.Name} in another company.");
                        }
                        break;

                    case EntityState.Modified:
                    case EntityState.Deleted:
                        if (isSystem)
                        {
                            break;
                        }

                        int originalCompanyId = entry.Property(x => x.CompanyId).OriginalValue;

                        if (originalCompanyId != tenantCompanyId || entry.Entity.CompanyId != tenantCompanyId)
                        {
                            throw new CrossTenantWriteException($"Cannot change {entry.Metadata.ClrType.Name} belonging to another company.");
                        }
                        break;
                }
            }

            // Shared rows (CompanyId null) are reference data only system code may write; a tenant
            // insert is always stamped into the tenant's own company.
            foreach (Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<ISharedOrCompanyOwned> entry in ChangeTracker.Entries<ISharedOrCompanyOwned>())
            {
                switch (entry.State)
                {
                    case EntityState.Added:
                        if (isSystem)
                        {
                            break;
                        }

                        if (tenantCompanyId is null)
                        {
                            throw new CrossTenantWriteException($"Cannot create {entry.Metadata.ClrType.Name}: the current user isn't linked to a company.");
                        }

                        if (entry.Entity.CompanyId is null)
                        {
                            entry.Entity.CompanyId = tenantCompanyId;
                        }
                        else if (entry.Entity.CompanyId != tenantCompanyId)
                        {
                            throw new CrossTenantWriteException($"Cannot create {entry.Metadata.ClrType.Name} in another company.");
                        }
                        break;

                    case EntityState.Modified:
                    case EntityState.Deleted:
                        if (isSystem)
                        {
                            break;
                        }

                        int? originalCompanyId = entry.Property(x => x.CompanyId).OriginalValue;

                        if (originalCompanyId is null || originalCompanyId != tenantCompanyId || entry.Entity.CompanyId != tenantCompanyId)
                        {
                            throw new CrossTenantWriteException($"Cannot change {entry.Metadata.ClrType.Name}: it is shared, or belongs to another company.");
                        }
                        break;
                }
            }

            // Built-in fixture modes and their channels have no CompanyId of their own; their ids are
            // fixed, so a tenant change to (or under) one can be refused without loading the parent.
            if (!isSystem)
            {
                bool touchesBuiltIn =
                    ChangeTracker.Entries<DmxFixtureMode>().Any(e => e.State != EntityState.Unchanged && e.State != EntityState.Detached
                        && BuiltInDmxFixtureDefinitions.Modes.Any(m => m.Id == e.Entity.Id || m.DefinitionId == e.Entity.DefinitionId))
                    || ChangeTracker.Entries<DmxFixtureModeChannel>().Any(e => e.State != EntityState.Unchanged && e.State != EntityState.Detached
                        && BuiltInDmxFixtureDefinitions.Modes.Any(m => m.Id == e.Entity.ModeId));

                if (touchesBuiltIn)
                {
                    throw new CrossTenantWriteException("Built-in fixture definitions can't be changed.");
                }
            }
        }
    }
}
