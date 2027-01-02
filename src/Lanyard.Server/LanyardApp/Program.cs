using Amazon.S3;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Lanyard.App;
using Lanyard.App.Components;
using Lanyard.Mcp;
using Lanyard.Application.Services;
using Lanyard.Application.Services.ErrorAlerts;
using Lanyard.Application.Services.Feedback;
using Lanyard.Application.Services.Health;
using Lanyard.Application.Services.Themes;
using Lanyard.Application.Services.Announcements;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Speech;
using Lanyard.Application.Services.MusicScheduling;
using Lanyard.Application.Services.Chat;
using Lanyard.Application.Services.ApplicationRoles;
using Lanyard.Application.Services.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.SignalR;
using Lanyard.Application.Services.Gdpr;
using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.Training;
using Lanyard.Application.Services.StaffDocuments;
using Lanyard.Application.Services.Compliance;
using Lanyard.Application.Services.Insights;
using Lanyard.Application.Services.Onboarding;
using Lanyard.Application.Services.Notifications;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.Home;
using Lanyard.Application.Services.WhatsOn;
using Lanyard.Application.Services.BookingImport;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Time;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Application.Services.LaserArena;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Branding;
using Lanyard.Application.Services.Dmx;
using Lanyard.Application.Services.Dmx.Ofl;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.DTO;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Reflection;
using System.Security.Claims;
using Lanyard.App.Components.Clients;
using Lanyard.App.Services;
using Lanyard.App.Services.Undo;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.ClientReleases;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.Checklists;
using Lanyard.App.Components.Layout;
using Lanyard.App.Services.Telemetry;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// Load local, git-ignored overrides (e.g. Clients:SharedSecret, connection strings) when present.
// Added after the default sources so it takes precedence for local development; it is optional and
// absent in production, where environment variables supply these values instead.
builder.Configuration
    .AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.local.json", optional: true, reloadOnChange: true);

if (builder.Environment.IsDevelopment() == false)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{Environment.GetEnvironmentVariable("PORT") ?? "8080"}");
}

// Visitors don't need to know what serves the site.
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

// The exporter reads its endpoint, protocol and headers from the standard OTEL_EXPORTER_OTLP_* variables
// (Railway sets them when tracing is on). Railway's receiver takes traces only, so metrics and logs are
// exported only when OTEL_METRICS_EXPORTER / OTEL_LOGS_EXPORTER are set to something other than "none".
var openTelemetry = builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(
        serviceName: Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") ?? "Lanyard.Server",
        serviceVersion: Environment.GetEnvironmentVariable("OTEL_SERVICE_VERSION") ?? typeof(Program).Assembly.GetName().Version?.ToString(),
        serviceInstanceId: Environment.MachineName))
    .WithTracing(tracing => tracing
        // A party page's address is its key, so it's never exported.
        .AddAspNetCoreInstrumentation(options => options.Filter = context => !Lanyard.App.PartyPages.PartyPageEndpoints.IsPartyPage(context.Request.Path)
            // Asked for all day long, and never interesting.
            && !Lanyard.App.Health.HealthEndpoints.IsHealthPage(context.Request.Path))
        .AddHttpClientInstrumentation()
        // Kiosk hub calls get their own trace, with the database work they do nested under them.
        .AddSource(TraceNoiseFilterProcessor.SignalRServerSourceName)
        // Each Blazor interaction gets its own trace (see BlazorInteractionTracingCircuitHandler); without
        // it, everything a tab does nests under its hours-long WebSocket request span.
        .AddSource(BlazorInteractionTracingCircuitHandler.ActivitySourceName)
        .AddSource(TraceNoiseFilterProcessor.ComponentsSourceName)
        .AddSource("Microsoft.AspNetCore.Components.Server.Circuits")
        // Npgsql's own ActivitySource: one CLIENT span per database command, EF Core queries included.
        .AddSource(TraceNoiseFilterProcessor.NpgsqlSourceName)
        .AddProcessor(new TraceNoiseFilterProcessor())
        .AddOtlpExporter());

if (IsOtelSignalExported("OTEL_METRICS_EXPORTER"))
{
    openTelemetry.WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddRuntimeInstrumentation()
        .AddOtlpExporter());
}

if (IsOtelSignalExported("OTEL_LOGS_EXPORTER"))
{
    openTelemetry.WithLogging(logging => logging.AddOtlpExporter());
}

bool IsOtelSignalExported(string variable) =>
    !string.Equals(builder.Configuration[variable], "none", StringComparison.OrdinalIgnoreCase);

builder.Services.AddSingleton<CircuitHandler, BlazorInteractionTracingCircuitHandler>();

// Add Razor Components with Interactive Server
builder.Services.AddRazorComponents(options => options.DetailedErrors = builder.Environment.IsDevelopment())
    .AddInteractiveServerComponents()
    // Circuit hub only (not the kiosk hub). Pinging every 5s lets the browser's 15s server timeout
    // (wwwroot/js/blazorStart.js) spot a socket that died silently while a phone was backgrounded.
    .AddHubOptions(options => options.KeepAliveInterval = TimeSpan.FromSeconds(5));

// Add HttpContextAccessor for accessing the current user
builder.Services.AddHttpContextAccessor();

builder.Services.AddScoped<ISecurityService, SecurityService>();
builder.Services.AddScoped<IGdprService, GdprService>();
builder.Services.AddScoped<IAccountDeletionService, AccountDeletionService>();
builder.Services.AddSingleton<IKioskCredentialService, KioskCredentialService>();
builder.Services.AddSingleton<IKioskMediaTokenService, KioskMediaTokenService>();
builder.Services.AddSingleton<ILoginAttemptThrottle, LoginAttemptThrottle>();
builder.Services.AddScoped<IKioskEnrolmentService, KioskEnrolmentService>();
builder.Services.AddScoped<IKioskSecurityService, KioskSecurityService>();
builder.Services.AddSingleton<KioskConnectionRegistry>();
builder.Services.AddScoped<ICurrentUserAccessor, CurrentUserAccessor>();
builder.Services.AddScoped<IFileService, FileService>();
builder.Services.AddScoped<IFileUsageService, FileUsageService>();
builder.Services.AddScoped<IFileLibraryService, FileLibraryService>();
builder.Services.AddSingleton<IFileLibraryEvents, FileLibraryEvents>();

// One bucket client for the whole process. FileService is scoped and used to build its own
// AmazonS3Client per instance - a new SDK client and HTTP pipeline for every request/circuit.
if (!builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<IAmazonS3>(_ => S3StorageClientFactory.CreateFromEnvironment());
}
builder.Services.AddScoped<IApplicationRolesService, ApplicationRolesService>();
builder.Services.AddScoped<IPlaylistService, PlaylistService>();
builder.Services.AddSingleton<IMusicLibraryEvents, MusicLibraryEvents>();
builder.Services.AddScoped<IMusicScheduleService, MusicScheduleService>();
// Singleton: it remembers what it last applied to each kiosk between ticks.
builder.Services.AddSingleton<IMusicScheduleEngine, MusicScheduleEngine>();
builder.Services.AddSingleton<IAudioClipPlaybackService, AudioClipPlaybackService>();
builder.Services.Configure<SpeechOptions>(builder.Configuration.GetSection(SpeechOptions.Section));
builder.Services.AddSingleton<PiperSpeechEngine>();
builder.Services.AddSingleton<ISpeechEngine>(sp => sp.GetRequiredService<PiperSpeechEngine>());
builder.Services.AddSingleton<ISpeechRenderService, SpeechRenderService>();
builder.Services.AddSingleton<ISpeechPreviewStore, SpeechPreviewStore>();
builder.Services.AddSingleton<ILiveSpeechStore, LiveSpeechStore>();
builder.Services.AddScoped<IVoicePresetService, VoicePresetService>();
builder.Services.AddScoped<ILiveAnnouncementService, LiveAnnouncementService>();
builder.Services.AddHostedService<LiveAnnouncementRetentionHostedService>();
builder.Services.AddScoped<IAudioClipService, AudioClipService>();
builder.Services.AddScoped<IAudioClipScheduleService, AudioClipScheduleService>();
builder.Services.AddSingleton<IAudioClipScheduleEngine, AudioClipScheduleEngine>();
builder.Services.AddHostedService<AudioClipScheduleHostedService>();
builder.Services.AddHostedService<MusicScheduleHostedService>();
builder.Services.AddScoped<IMusicService, MusicService>();
builder.Services.AddScoped<IClientService, ClientService>();
builder.Services.AddHttpClient<IGitHubClientReleaseSource, GitHubClientReleaseSource>(client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<IClientReleaseCatalogService, ClientReleaseCatalogService>();
builder.Services.AddScoped<IClientUpdatePolicyService, ClientUpdatePolicyService>();
builder.Services.AddScoped<IClientReleaseAdminService, ClientReleaseAdminService>();
builder.Services.AddScoped<IClientDiagnosticsService, ClientDiagnosticsService>();
builder.Services.AddScoped<IKioskSelfTestService, KioskSelfTestService>();
builder.Services.AddScoped<IDisplayIdentifyService, DisplayIdentifyService>();
builder.Services.AddScoped<IPacketCaptureService, PacketCaptureService>();
builder.Services.AddScoped<IPacketRecordingUploadService, PacketRecordingUploadService>();
builder.Services.AddScoped<ILaserGameStatusIngestService, LaserGameStatusIngestService>();
builder.Services.AddSingleton<ILiveGunNames, LiveGunNames>();
builder.Services.AddScoped<IGunNameService, GunNameService>();
builder.Services.AddScoped<IKioskHealthService, KioskHealthService>();
builder.Services.AddScoped<IKioskClientListService, KioskClientListService>();
builder.Services.AddScoped<IKioskSettingsService, KioskSettingsService>();
builder.Services.AddScoped<IKioskActions, KioskActions>();
builder.Services.AddScoped<IKioskOfflineManifestService, KioskOfflineManifestService>();
builder.Services.Configure<KioskHealthOptions>(builder.Configuration.GetSection(KioskHealthOptions.SectionName));
builder.Services.AddScoped<IProjectionProgramService, ProjectionProgramService>();
builder.Services.AddSingleton<ShowLocks>();
builder.Services.AddSingleton<IShowPublishEvents, ShowPublishEvents>();
builder.Services.AddScoped<IShowService, ShowService>();
builder.Services.AddScoped<IChannelScheduleService, ChannelScheduleService>();
builder.Services.AddSingleton<IShowConversionService, ShowConversionService>();
builder.Services.AddSingleton<ISceneConditionService, SceneConditionService>();
builder.Services.AddHostedService<ShowConversionHostedService>();
builder.Services.AddScoped<ICourseService, CourseService>();
builder.Services.AddScoped<ICourseAssignmentService, CourseAssignmentService>();
builder.Services.AddScoped<ITrainingAnalyticsService, TrainingAnalyticsService>();
builder.Services.AddScoped<ITrainingBrandingResolver, TrainingBrandingResolver>();
builder.Services.AddScoped<ICertificateService, CertificateService>();
builder.Services.AddScoped<ICompanyLocationService, CompanyLocationService>();
builder.Services.AddScoped<ILocationOpeningHoursService, LocationOpeningHoursService>();
builder.Services.AddScoped<IAppIconService, AppIconService>();
builder.Services.AddScoped<ICurrentLocationContext, CurrentLocationContextService>();
builder.Services.AddScoped<ICompanyFeatureService, CompanyFeatureService>();
builder.Services.AddScoped<ITwoFactorPolicyService, TwoFactorPolicyService>();
builder.Services.AddScoped<IPasskeyService, PasskeyService>();
builder.Services.AddScoped<IStaffDocumentTypeService, StaffDocumentTypeService>();
builder.Services.AddScoped<IStaffDocumentService, StaffDocumentService>();
builder.Services.AddScoped<IComplianceService, ComplianceService>();
builder.Services.AddScoped<IDemandInsightsService, DemandInsightsService>();
builder.Services.AddScoped<IOnboardingService, OnboardingService>();
builder.Services.AddScoped<IStaffPositionService, StaffPositionService>();
builder.Services.AddScoped<IRequiredTrainingService, RequiredTrainingService>();
builder.Services.AddScoped<IContractRequirementService, ContractRequirementService>();
builder.Services.AddScoped<IStaffBulkUpdateService, StaffBulkUpdateService>();
builder.Services.AddScoped<IClockInPinService, ClockInPinService>();
builder.Services.AddScoped<ISchedulingSettingsService, SchedulingSettingsService>();
builder.Services.AddScoped<IRotaService, RotaService>();
builder.Services.AddScoped<IShiftSuggestionService, ShiftSuggestionService>();
builder.Services.AddScoped<IStaffAvailabilityService, StaffAvailabilityService>();
builder.Services.AddScoped<IYoungWorkerService, YoungWorkerService>();
builder.Services.AddScoped<IShiftTemplateService, ShiftTemplateService>();
builder.Services.AddScoped<IChecklistService, ChecklistService>();
builder.Services.AddScoped<IChecklistRunService, ChecklistRunService>();
builder.Services.AddScoped<IRotaAutoBuildService, RotaAutoBuildService>();
builder.Services.AddScoped<IRotaHolidayService, RotaHolidayService>();
builder.Services.AddScoped<ITemplateLearningService, TemplateLearningService>();
builder.Services.AddScoped<IPartyBookingService, PartyBookingService>();
builder.Services.AddScoped<IPartyRequestService, PartyRequestService>();
builder.Services.AddScoped<IPartySettingsService, PartySettingsService>();
builder.Services.AddScoped<IPartyRoomService, PartyRoomService>();
builder.Services.AddScoped<IPartyRoomAssigner, PartyRoomAssigner>();
builder.Services.AddScoped<IPartyAutoRoomService, PartyAutoRoomService>();
builder.Services.AddScoped<IPartyStaffingService, PartyStaffingService>();
builder.Services.AddScoped<IPartyTemplateService, PartyTemplateService>();
builder.Services.AddScoped<IPartyDocumentService, PartyDocumentService>();
builder.Services.AddScoped<IPartyDayService, PartyDayService>();
builder.Services.AddSingleton<IPartyDayEventBus, PartyDayEventBus>();
builder.Services.AddScoped<IPartyPageService, PartyPageService>();
builder.Services.AddScoped<IPublicPartyPageService, PublicPartyPageService>();
builder.Services.AddHostedService<AllergyRetentionHostedService>();
builder.Services.AddScoped<IWhatsOnSource, PartyWhatsOnSource>();
builder.Services.AddScoped<IWhatsOnService, WhatsOnService>();
builder.Services.AddScoped<IKioskPlaceService, KioskPlaceService>();
builder.Services.AddSingleton<IKioskSessionService, KioskSessionService>();
builder.Services.AddScoped<IKioskSignInLogService, KioskSignInLogService>();
builder.Services.AddScoped<Lanyard.App.Components.Dashboards.WidgetPressCheck>();
builder.Services.AddSingleton<IKioskPinThrottle, KioskPinThrottle>();
builder.Services.AddSingleton<IKioskQrCodes, KioskQrCodes>();
builder.Services.AddScoped<IKioskSignInService, KioskSignInService>();
builder.Services.AddScoped<IArenaScreenService, ArenaScreenService>();
builder.Services.AddScoped<Lanyard.Application.Services.LaserGames.ILaserGameShareService, Lanyard.Application.Services.LaserGames.LaserGameShareService>();
builder.Services.AddScoped<IHomeDayService, HomeDayService>();

// Just Step Online booking import. The client drives the login + report by hand, so its HTTP
// handler keeps cookies and redirects off; the service and the two background jobs do the rest.
builder.Services.AddHttpClient(JustStepClient.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(45);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LanyardBookingImport/1.0");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddSingleton<IJustStepClient, JustStepClient>();
builder.Services.AddScoped<IBookingImportService, BookingImportService>();
builder.Services.Configure<BookingImportRetentionOptions>(builder.Configuration.GetSection(BookingImportRetentionOptions.SectionName));
builder.Services.AddHostedService<JustStepImportHostedService>();
builder.Services.AddHostedService<BookingImportRetentionHostedService>();

builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.Configure<SiteHealthOptions>(options => options.Read(builder.Configuration.GetSection(SiteHealthOptions.SectionName)));
builder.Services.AddSingleton<ISiteHealthService, SiteHealthService>();
// Counts the errors everything else logs, and tells Platform Admins when they jump.
builder.Services.Configure<ErrorAlertOptions>(options => options.Read(builder.Configuration.GetSection(ErrorAlertOptions.SectionName)));
builder.Services.AddSingleton<ErrorTally>();
builder.Services.AddSingleton<ILoggerProvider, ErrorTallyLoggerProvider>();
builder.Services.AddHostedService<ErrorAlertHostedService>();
builder.Services.AddSingleton<ITerminalEphemeralTokenService, TerminalEphemeralTokenService>();
builder.Services.AddSingleton<ITerminalEventBus, TerminalEventBus>();
builder.Services.AddSingleton<ITimeOffEventBus, TimeOffEventBus>();
builder.Services.AddSingleton<IShiftClaimEventBus, ShiftClaimEventBus>();
builder.Services.AddSingleton<IKioskFleetEventBus, KioskFleetEventBus>();
builder.Services.AddSingleton<IClientEqualiserEventBus, ClientEqualiserEventBus>();
builder.Services.AddSingleton<IOperationsAlertEventBus, OperationsAlertEventBus>();
builder.Services.AddSingleton<IOperationsAlertWriter, OperationsAlertWriter>();
builder.Services.AddScoped<IOperationsAlertService, OperationsAlertService>();
builder.Services.Configure<OperationsAlertOptions>(builder.Configuration.GetSection(OperationsAlertOptions.SectionName));
builder.Services.AddHostedService<OperationsAlertRetentionHostedService>();
builder.Services.AddHostedService<MissedClockInAlertHostedService>();
builder.Services.AddHostedService<ChecklistMissedAlertHostedService>();
builder.Services.AddSingleton<IPartyStaffingWatch, PartyStaffingWatch>();
builder.Services.AddHostedService<PartyStaffingRecheckHostedService>();
builder.Services.AddHostedService<ComplianceAlertSweepHostedService>();
builder.Services.AddSingleton<IKioskClientListCache, KioskClientListCache>();
builder.Services.AddScoped<IShiftClaimService, ShiftClaimService>();
builder.Services.AddSingleton<IChatEventBus, ChatEventBus>();
builder.Services.AddSingleton<IChatPresence, ChatPresence>();
builder.Services.AddSingleton<IChatTyping, ChatTyping>();
builder.Services.AddScoped<IChatService, ChatService>();
builder.Services.AddScoped<IChatModerationService, ChatModerationService>();
builder.Services.AddScoped<IFeedbackService, FeedbackService>();
builder.Services.AddHostedService<ChatDigestHostedService>();
builder.Services.AddHostedService<ChatRetentionHostedService>();
builder.Services.AddHostedService<TemplateSuggestionHostedService>();
builder.Services.AddHostedService<YoungWorkerCleanupHostedService>();
builder.Services.AddScoped<ChatUnreadTracker>();
builder.Services.AddSingleton<Lanyard.App.Services.IPrerenderHandoff, Lanyard.App.Services.PrerenderHandoff>();
// What the staff app shell (sidebar, top bar, search, tab bar) shows - one per circuit.
builder.Services.AddScoped<Lanyard.App.Components.Layout.Staff.Shell.ShellNavState>();
// "Deleted. Undo" in place of "Are you sure?" (see IUndoService) - one per circuit. What's held back
// for Undo is carried out when its circuit closes or the app stops, not dropped.
builder.Services.AddScoped<IUndoService, UndoService>();
builder.Services.AddScoped<CircuitHandler, UndoCircuitHandler>();
builder.Services.AddScoped<Lanyard.App.Services.CircuitConnection>();
builder.Services.AddScoped<Lanyard.App.Services.ICircuitConnection>(sp => sp.GetRequiredService<Lanyard.App.Services.CircuitConnection>());
builder.Services.AddScoped<CircuitHandler>(sp => sp.GetRequiredService<Lanyard.App.Services.CircuitConnection>());
builder.Services.AddSingleton<UndoShutdownFlush>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UndoShutdownFlush>());
builder.Services.AddScoped<IClockInTerminalService, ClockInTerminalService>();
builder.Services.AddScoped<ICalendarFeedService, CalendarFeedService>();
builder.Services.AddScoped<ITimeEntryService, TimeEntryService>();
builder.Services.AddScoped<ITimesheetExportService, TimesheetExportService>();
builder.Services.AddScoped<ITimeOffPolicyService, TimeOffPolicyService>();
builder.Services.AddScoped<ITimeOffService, TimeOffService>();
builder.Services.AddHostedService<CourseRecurrenceHostedService>();
builder.Services.AddHostedService<TrainingDueSoonHostedService>();
builder.Services.AddHostedService<StaffDocumentExpiryReminderHostedService>();
builder.Services.AddHostedService<FileBinPurgeHostedService>();
builder.Services.AddHostedService<FileThumbnailBackfillHostedService>();
builder.Services.AddSingleton<NotificationDispatcher>();
builder.Services.AddSingleton<INotificationDispatcher>(sp => sp.GetRequiredService<NotificationDispatcher>());
builder.Services.AddScoped<INotificationDeliverer, NotificationDeliverer>();
builder.Services.Configure<PushOptions>(builder.Configuration.GetSection("Push"));
builder.Services.Configure<Lanyard.Application.Services.MobileApp.MobileAppOptions>(builder.Configuration.GetSection(Lanyard.Application.Services.MobileApp.MobileAppOptions.SectionName));
builder.Services.AddSingleton(sp => VapidKeys.Create(
    sp.GetRequiredService<IOptions<PushOptions>>().Value,
    sp.GetRequiredService<IOptions<EmailOptions>>().Value.PublicBaseUrl,
    builder.Environment.IsDevelopment(),
    sp.GetRequiredService<ILogger<VapidKeys>>()));
builder.Services.AddHttpClient(WebPushSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
// The iPhone and Android apps' notifications (Firebase / Apple); off until Push__Native__* is set.
builder.Services.Configure<NativePushOptions>(builder.Configuration.GetSection(NativePushOptions.SectionName));
builder.Services.AddHttpClient(NativePushClient.FcmHttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient(NativePushClient.ApnsHttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<INativePushClient, NativePushClient>();
builder.Services.AddScoped<IPushSender, WebPushSender>();
builder.Services.AddScoped<IPushSubscriptionService, PushSubscriptionService>();
builder.Services.AddScoped<INotificationPreferenceService, NotificationPreferenceService>();
builder.Services.AddScoped<ISeasonalThemeService, SeasonalThemeService>();
builder.Services.AddScoped<SeasonalThemeState>();
builder.Services.AddScoped<IAppInstallationService, AppInstallationService>();
builder.Services.AddScoped<IStaffReadinessService, StaffReadinessService>();
builder.Services.AddHostedService<PushDeviceCleanupHostedService>();
builder.Services.AddHostedService<NotificationDeliveryHostedService>();
builder.Services.AddHostedService<ShiftReminderHostedService>();
builder.Services.AddScoped<IDashboardService, DashboardService>();
builder.Services.AddScoped<IKioskTextWidgetService, KioskTextWidgetService>();
builder.Services.AddScoped<IWidgetVisibilityService, WidgetVisibilityService>();
builder.Services.AddScoped<ISignalRProjectionControlHub, SignalRControlHub>();
builder.Services.AddScoped<ITimeService, TimeService>();
builder.Services.AddScoped<IDmxSceneService, DmxSceneService>();
builder.Services.AddScoped<IDmxFixtureService, DmxFixtureService>();
builder.Services.AddScoped<IDmxFixtureDefinitionService, DmxFixtureDefinitionService>();
builder.Services.AddScoped<IDmxDeskService, DmxDeskService>();
builder.Services.AddScoped<IDashboardPressCheck, DashboardPressCheck>();
builder.Services.AddScoped<IDmxSceneButtonService, DmxSceneButtonService>();
builder.Services.AddScoped<IAutomationButtonService, AutomationButtonService>();
builder.Services.AddSingleton<DmxScenePresses>();
// The Open Fixture Library snapshot is read-only and the same for everyone: load and index it once.
builder.Services.AddSingleton<IOflFixtureParser, OflFixtureParser>();
builder.Services.AddSingleton<IOflCatalogueService, OflCatalogueService>();

builder.Services.AddSingleton<ILaserGameStatusStore, LaserGameStatusStore>();
builder.Services.AddSingleton<IClientDiagnosticsStore, ClientDiagnosticsStore>();
builder.Services.AddSingleton<IHallOfFameCache, HallOfFameCache>();
builder.Services.AddSingleton<IPacketCaptureStore, PacketCaptureStore>();
builder.Services.AddSingleton<IKioskHistoryExchange, KioskHistoryExchange>();
builder.Services.AddScoped<IGameResultService, GameResultService>();
builder.Services.AddSingleton<SignalRProjectionControlHubEvents>();
builder.Services.AddSingleton<IVideoStreamTokenService, VideoStreamTokenService>();
builder.Services.AddSingleton<IVideoStreamSignalingService, VideoStreamSignalingService>();
builder.Services.Configure<VideoStreamingOptions>(builder.Configuration.GetSection("VideoStreaming"));
// Playback state lives in this singleton; everything takes it through the interface.
builder.Services.AddSingleton<IMusicPlayerService, MusicPlayerService>();
builder.Services.AddScoped<ISongAnalysisService, SongAnalysisService>();
builder.Services.AddSingleton<ISongAnalysisQueue, SongAnalysisQueue>();
builder.Services.AddSingleton<IBeatClockService, BeatClockService>();
builder.Services.AddHostedService<SongAnalysisHostedService>();
builder.Services.AddSingleton<DmxService>();
builder.Services.AddSingleton<IDmxService>(sp => sp.GetRequiredService<DmxService>());
builder.Services.AddSingleton<IDmxClientService>(sp => sp.GetRequiredService<DmxService>());
builder.Services.AddSingleton<IDmxSceneRunnerService, DmxSceneRunnerService>();
builder.Services.AddHostedService<DmxOutputStatePersister>();

// Data sources a projection parameter can be bound to. Every key in ProjectionBindingCatalogue needs
// one here, or that binding silently shows its fallback forever (a test checks the two match).
builder.Services.AddSingleton<IProjectionBindingSource, LastGameWinnerBindingSource>();
builder.Services.AddSingleton<IProjectionBindingSource, TopScoreTodayBindingSource>();
builder.Services.AddSingleton<IProjectionBindingSource, OpeningHoursTodayBindingSource>();
builder.Services.AddSingleton<IProjectionBindingSource, PartyWelcomeBindingSource>();
builder.Services.AddSingleton<IProjectionBindingSource, PartyChildNameBindingSource>();
builder.Services.AddSingleton<IProjectionBindingSource, PartyNextUpBindingSource>();
builder.Services.AddSingleton<IProjectionBindingSource, GameTimeLeftBindingSource>();
builder.Services.AddSingleton<IProjectionBindingSource, GameLeadingTeamBindingSource>();
builder.Services.AddSingleton<IProjectionBindingResolver, ProjectionBindingResolver>();

builder.Services.AddSingleton<IProjectionProgramRunnerService, ProjectionProgramRunnerService>();
builder.Services.AddHostedService<ProjectionProgramCompletionListener>();

builder.Services.AddSingleton<IPartyScheduleProvider, PartyScheduleProvider>();
builder.Services.AddSingleton<AutomationEngineService>();
// One instance under both types: the hosted services drain its channels through the concrete type,
// everything else uses the interface.
builder.Services.AddSingleton<IAutomationEngineService>(sp => sp.GetRequiredService<AutomationEngineService>());
builder.Services.AddSingleton<IActionExecutor, MusicControlActionExecutor>();
builder.Services.AddSingleton<IActionExecutor, StartProjectionProgramActionExecutor>();
builder.Services.AddSingleton<IActionExecutor, StopProjectionProgramActionExecutor>();
builder.Services.AddSingleton<IActionExecutor, DmxSceneControlActionExecutor>();
builder.Services.AddSingleton<IActionExecutor, ProjectionProgramControlActionExecutor>();
builder.Services.AddSingleton<IActionExecutor, AudioClipActionExecutor>();
builder.Services.AddSingleton<IActionRunner, ActionRunner>();
builder.Services.AddSingleton<ISceneCueLights, SceneCueLights>();
builder.Services.AddSingleton<SceneCueService>();
builder.Services.AddSingleton<ISceneCueService>(sp => sp.GetRequiredService<SceneCueService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SceneCueService>());
builder.Services.AddScoped<IShowCueService, ShowCueService>();
builder.Services.AddScoped<IAutomationRuleService, AutomationRuleService>();
builder.Services.AddScoped<IAutomationLogService, AutomationLogService>();
builder.Services.AddHostedService<AutomationEngineHostedService>();
builder.Services.AddHostedService<GameDataTriggerHostedService>();
builder.Services.Configure<AutomationExecutionLogOptions>(builder.Configuration.GetSection(AutomationExecutionLogOptions.SectionName));
builder.Services.AddHostedService<AutomationExecutionRetentionHostedService>();
builder.Services.Configure<KioskSelfTestOptions>(builder.Configuration.GetSection(KioskSelfTestOptions.SectionName));
builder.Services.AddHostedService<KioskSelfTestRetentionHostedService>();
builder.Services.AddSingleton<IKioskCameraCheck, KioskCameraCheck>();
builder.Services.AddSingleton<IKioskSelfTestExecutor, KioskSelfTestExecutor>();
builder.Services.AddHostedService<KioskNightlyTestHostedService>();
builder.Services.Configure<KioskTimelineOptions>(builder.Configuration.GetSection(KioskTimelineOptions.SectionName));
builder.Services.AddSingleton<KioskEventLog>();
builder.Services.AddSingleton<IKioskEventLog>(sp => sp.GetRequiredService<KioskEventLog>());
builder.Services.AddHostedService<KioskEventHostedService>();
builder.Services.AddScoped<IKioskTimelineService, KioskTimelineService>();
builder.Services.Configure<KioskSignInOptions>(builder.Configuration.GetSection(KioskSignInOptions.SectionName));
builder.Services.AddHostedService<KioskSessionHostedService>();
builder.Services.AddHostedService<IdleTriggerHostedService>();
builder.Services.AddHostedService<ScheduledTriggerHostedService>();
builder.Services.AddHostedService<PartyTriggerHostedService>();
builder.Services.AddHostedService<KioskAlertMonitorHostedService>();

builder.Services.AddScoped<IClientZoneScoreboardService, ClientZoneScoreboardService>();

builder.Services.AddScoped<IAnnouncementService, AnnouncementService>();

// Kiosks report lists (cached songs, screens, devices) in single messages; a few hundred
// cached songs overflow the 32 KB default and the hub drops the connection. Raised for the
// kiosk hub only: global HubOptions would also apply to every Blazor circuit.
builder.Services.AddSignalR()
    .AddHubOptions<SignalRControlHub>(options =>
    {
        options.MaximumReceiveMessageSize = 256 * 1024;

        // Gives every hub call the kiosk's company, so the tenant filter applies to it.
        options.AddFilter<KioskHubFilter>();
    });


string? informationalVersion = Assembly
    .GetExecutingAssembly()
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
    .InformationalVersion ?? "0.0.0";

builder.Services.AddSingleton(new AppInfo
{
    Version = informationalVersion
});

builder.Services.AddSingleton<IReleaseNotesService, ReleaseNotesService>();

// Configure Database
string? connectionString = builder.Configuration.GetConnectionString("DefaultConnection");

if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "Connection string 'DefaultConnection' is not configured. Set the "
        + "ConnectionStrings__DefaultConnection environment variable (production) or run the "
        + "local docker-compose Postgres for development.");
}

builder.Services.AddDbContextFactory<ApplicationDbContext>(options =>
    options.UseNpgsql(connectionString, b =>
    {
        b.MigrationsAssembly("Lanyard.Infrastructure");

        // Several read paths Include two or more collections at once (a course with its
        // sections, questions, options, attempts and answers; a program's steps with template
        // parameters and parameter values). As one SQL statement those multiply into a row per
        // combination of child rows, each repeating the parent's large text columns. Split
        // queries load each collection with its own statement instead.
        b.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
    }));

// Company tenancy: every context a component or scoped service gets is filtered to the caller's
// company. See AddCompanyTenancy for how singletons are handled.
builder.Services.AddCompanyTenancy();

// The public demo company (off unless Demo__Enabled is set; see DemoOptions).
builder.Services.Configure<PublicSiteOptions>(builder.Configuration.GetSection(PublicSiteOptions.SectionName));
builder.Services.Configure<DemoOptions>(builder.Configuration.GetSection(DemoOptions.SectionName));
builder.Services.AddSingleton<IDemoDirectory, DemoDirectory>();
builder.Services.AddScoped<IDemoGuard, DemoGuard>();
builder.Services.AddScoped<Lanyard.App.Components.Demo.DemoBrandingState>();
builder.Services.AddScoped<Lanyard.App.Components.Notifications.CornerPromptCoordinator>();
builder.Services.AddScoped<Lanyard.App.Components.Layout.Staff.FeedbackPanelState>();
builder.Services.AddScoped<IWebsiteBrandingService, WebsiteBrandingService>();
// Fetches websites demo visitors paste in: public internet only (PublicAddressGuard), briefly.
builder.Services.AddHttpClient(WebsiteBrandingService.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; LanyardBrandingPreview/1.0; +https://lanyard.benjaminmercer.co.uk)");
    })
    .ConfigurePrimaryHttpMessageHandler(PublicAddressGuard.CreateHandler);
builder.Services.AddSingleton<IDemoResetService, DemoResetService>();
builder.Services.AddHostedService<DemoResetHostedService>();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddDatabaseDeveloperPageExceptionFilter();
}

// Configure Identity with minimal settings
builder.Services.AddIdentity<UserProfile, ApplicationRole>(options =>
{
    options.SignIn.RequireConfirmedAccount = false;
    options.Password.RequireNonAlphanumeric = false;

    // Brute-force protection: lock an account after repeated failed sign-ins.
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);

    // v3 adds the passkey table for Face ID / fingerprint sign-in. See ApplicationDbContext.OnModelCreating,
    // which keeps v2's column-length caps from narrowing existing columns.
    options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddSignInManager()
.AddDefaultTokenProviders();

// Passkeys: sign in with Face ID, Touch ID or an Android fingerprint/face unlock (WebAuthn).
builder.Services.Configure<IdentityPasskeyOptions>(options =>
{
    // The phone must actually check it's the owner (biometric or device PIN) every time. That's
    // what lets a passkey sign-in stand in for both the password and the 2FA code.
    options.UserVerificationRequirement = "required";

    // Discoverable credentials: the phone offers the account itself, so signing in needs no username.
    options.ResidentKeyRequirement = "required";

    // The domain passkeys are bound to. Blank uses the request's host, which is right for local
    // development. Set Passkeys__ServerDomain in production: AllowedHosts is "*" behind the proxy,
    // so the host header alone shouldn't decide it. Changing it later strands every existing passkey.
    string? serverDomain = builder.Configuration["Passkeys:ServerDomain"];
    options.ServerDomain = string.IsNullOrWhiteSpace(serverDomain) ? null : serverDomain.Trim();

    // The site's own origin as usual, plus the Android app's (its WebView makes passkeys as the app).
    options.ValidateOrigin = context =>
    {
        Lanyard.Application.Services.MobileApp.MobileAppOptions app = context.HttpContext.RequestServices
            .GetRequiredService<IOptions<Lanyard.Application.Services.MobileApp.MobileAppOptions>>().Value;
        string? requestOrigin = context.HttpContext.Request.Headers.Origin is [string single] ? single : null;
        return ValueTask.FromResult(Lanyard.Application.Services.MobileApp.PasskeyOrigins.IsValid(
            context.Origin, context.CrossOrigin, requestOrigin, app));
    };
});

builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
{
    // Default token lifespan is 1 day; extended for the invite-email use case, where the
    // email may sit unread longer than a same-session password reset. ChangePasswordAsync
    // (admin-driven) generates and consumes its token in the same call, so this is safe there too.
    options.TokenLifespan = TimeSpan.FromDays(7);
});

// ASP.NET Identity's SecurityStampValidator periodically (every 30 minutes by default)
// rebuilds the cookie principal from the user/role store via CreateUserPrincipalAsync.
// The location claim is issued at sign-in only and is not backed by the user store, so
// without this hook it would be silently dropped from the refreshed principal - breaking
// every location-scoped page for any session that outlives the validation interval.
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.OnRefreshingPrincipal = context =>
    {
        Claim? locationClaim = context.CurrentPrincipal?.FindFirst(LocationClaimTypes.LocationId);

        if (locationClaim is not null && context.NewPrincipal?.Identity is ClaimsIdentity identity)
        {
            identity.AddClaim(locationClaim);
        }

        return Task.CompletedTask;
    };
});

// Kiosks have no user login: they authenticate with their own credential (or, until it's switched
// off, the old shared secret). See KioskAuthenticationHandler. Never the default scheme, so a
// kiosk can't satisfy a plain [Authorize] meant for staff.
builder.Services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, KioskAuthenticationHandler>(KioskAuthenticationDefaults.Scheme, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(KioskAuthenticationDefaults.HubPolicy, policy => policy
        .AddAuthenticationSchemes(KioskAuthenticationDefaults.Scheme)
        .RequireAuthenticatedUser()
        .RequireClaim(KioskClaimTypes.ClientId));
});

// Configure cookie to persist login across sessions. Only applies when "Keep me signed in" is
// ticked - otherwise it's a session cookie the browser drops on close (which on a phone is
// whenever the OS kills the installed app). Sliding, so anyone who opens the app at least once
// every ~45 days stays signed in; password changes still sign them out via the security stamp.
builder.Services.ConfigureApplicationCookie(options =>
{
    options.ExpireTimeSpan = TimeSpan.FromDays(90);
    options.SlidingExpiration = true;
    options.LoginPath = "/HandleLogin";
    options.LogoutPath = "/HandleLogout";
    // Signed in, but the role doesn't allow the page: say so, rather than asking them to sign in again.
    options.AccessDeniedPath = "/no-access";

    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;

    // Only send the auth cookie over HTTPS in non-development environments (dev may run on
    // plain-HTTP localhost). Prevents the session cookie leaking over cleartext in production.
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
});

if (builder.Environment.IsDevelopment() == false)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    });
}

builder.Services.AddMemoryCache();

// Add custom authentication state provider
builder.Services.AddScoped<AuthenticationStateProvider, IdentityAuthenticationStateProvider>();
builder.Services.AddCascadingAuthenticationState();

// Add Controllers for API endpoints
builder.Services.AddControllers();

builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("Email"));
builder.Services.AddHttpClient<IEmailService, EmailService>(client =>
{
    client.BaseAddress = new Uri("https://api.resend.com/");
});

// Add FluentUI Components
builder.Services.AddFluentUIComponents(configuration =>
{
    configuration.Toast.Position = ToastPosition.TopEnd;
    configuration.Toast.Lifetime = TimeSpan.FromSeconds(5);
});

builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("ip-fixed", httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 25,
            Window = TimeSpan.FromMinutes(1),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0
        });
    });

    // Each lookup makes the server fetch a site (and up to a few of its files), so it's tighter than
    // the general limit.
    options.AddPolicy(Lanyard.API.Controllers.DemoBrandingController.RateLimitPolicy, httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 6,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    // A kiosk asks for a pairing code once, and again every 15 minutes while nobody approves it.
    // Several kiosks can share a venue's IP, so this allows a room full of them being set up at once.
    options.AddPolicy(Lanyard.API.Controllers.KioskEnrolmentController.RateLimitPolicy, httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    // The homepage contact form emails a real inbox, so a handful of messages per visitor is plenty.
    options.AddPolicy(Lanyard.API.Controllers.ContactController.RateLimitPolicy, httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(15),
            QueueLimit = 0
        });
    });

    // A whole game of players scans the same code at once from the venue's wifi, so they share an
    // address. High enough for several games' worth, low enough to stop one address hammering it.
    options.AddPolicy(Lanyard.App.LaserGames.SharedGameEndpoint.RateLimitPolicy, httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 300,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    // Nobody can guess a link's code; this only stops one address hammering the pages. Guests at one
    // school or on one phone network can share an address.
    options.AddPolicy(Lanyard.App.PartyPages.PartyPageEndpoints.RateLimitPolicy, httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    // Per feed, not per address: Google and Apple poll every subscriber's calendar from a shared
    // pool of addresses. A real calendar app polls at most a few times an hour.
    options.AddPolicy(Lanyard.API.Controllers.CalendarFeedController.RateLimitPolicy, httpContext =>
    {
        return RateLimitPartition.GetFixedWindowLimiter(Lanyard.API.Controllers.CalendarFeedController.PartitionKey(httpContext), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 30,
            Window = TimeSpan.FromHours(1),
            QueueLimit = 0
        });
    });

    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsync("Too many requests.", token);
    };
});

// AI agents: /mcp, signed in to with a person's access key. Set Mcp__Enabled=false to switch it off.
builder.Services.AddLanyardMcp();

builder.Services.AddDataProtection()
    .PersistKeysToDbContext<ApplicationDbContext>();

var app = builder.Build();

if (app.Environment.IsDevelopment() == false)
{
    app.UseForwardedHeaders();
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseRateLimiter();

// Per-user date/time format from the culture cookie (see UserCultureCookie). Cookie only: the
// browser's Accept-Language must not override an explicit preference, and nothing in the app
// switches culture via the query string. Defaults to en-GB (the business is UK based).
RequestLocalizationOptions localizationOptions = new RequestLocalizationOptions()
    .SetDefaultCulture(UserCultureCookie.DefaultCulture)
    .AddSupportedCultures(UserCultureCookie.SupportedCultures)
    .AddSupportedUICultures(UserCultureCookie.SupportedCultures);
localizationOptions.RequestCultureProviders = [new CookieRequestCultureProvider()];
app.UseRequestLocalization(localizationOptions);

PublicSiteOptions publicSite = app.Services.GetRequiredService<IOptions<PublicSiteOptions>>().Value;

string connectSrc = app.Environment.IsDevelopment() ? "'self' wss: ws://localhost:*" : "'self' wss:";

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";

    // Everything is kept out of search results except the public homepage on the public host.
    if (!publicSite.IsIndexable(context.Request))
    {
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }

    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; " +
        // Every script and stylesheet is served from Lanyard itself; third-party libraries are
        // vendored under wwwroot/lib (see its README) rather than loaded from a CDN.
        "script-src 'self' 'unsafe-inline'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "font-src 'self' data:; " +
        // blob: for the demo's "try your own branding" logo, which never leaves the visitor's browser.
        "img-src 'self' data: blob:; " +
        $"connect-src {connectSrc}; " +
        "frame-ancestors 'self';";

    await next();
});

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseBareMcpStatusCodes();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

// The store app opens on the sign-in page, never the public homepage that sells Lanyard to venues.
// This covers full page loads; MainLayout covers navigating to "/" inside an open app.
app.Use(async (context, next) =>
{
    if (HttpMethods.IsGet(context.Request.Method)
        && Lanyard.Application.Services.MobileApp.LanyardAppWelcome.ShouldSkipPublicHome(context.Request.Path.Value ?? string.Empty,
            context.User.Identity?.IsAuthenticated == true, context.Request.Headers.UserAgent.ToString()))
    {
        context.Response.Redirect("/login");
        return;
    }

    await next();
});

app.UseAntiforgery();

// The kiosk control hub. Only kiosks the server knows get in (see KioskAuthenticationHandler);
// an unknown kiosk is turned away at negotiate rather than created.
app.MapHub<SignalRControlHub>("/websocket")
    .RequireAuthorization(KioskAuthenticationDefaults.HubPolicy);

// The "ip-fixed" limiter (25/min per IP) is a brute-force guard for the auth endpoints and is
// applied on AuthController itself. It must not cover the file/audio/logo/certificate
// controllers: kiosks and staff behind one venue NAT share an IP, and a thumbnail grid or a
// kiosk warming its song cache burns through 25 requests in seconds.
app.MapControllers();

if (app.Configuration.IsLanyardMcpEnabled())
{
    app.MapLanyardMcp();
}

// The training help's old address, kept so bookmarks and links in emails still work.
app.MapGet("/manage/training/help", () => Results.Redirect("/help/training")).AllowAnonymous();

Lanyard.App.Health.HealthEndpoints.Map(app);
Lanyard.App.LaserGames.SharedGameEndpoint.Map(app);
Lanyard.App.PartyPages.PartyPageEndpoints.Map(app);

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

if (builder.Environment.IsDevelopment() == false)
{
    using (IServiceScope scope = app.Services.CreateScope())
    {
        IDbContextFactory<ApplicationDbContext> factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();

        await using ApplicationDbContext db = await factory.CreateDbContextAsync();

        await db.Database.MigrateAsync();
    }
}

await DatabaseSeeder.SeedAsync(app.Services);

app.Run();

public partial class Program;
