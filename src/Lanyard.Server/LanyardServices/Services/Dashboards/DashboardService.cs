using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services;

public class DashboardService(IDbContextFactory<ApplicationDbContext> factory, ISecurityService securityService) : IDashboardService
{
    // Building and changing dashboards is for Admins and Managers. The editor's route already
    // says so, but the check lives here too so nothing else that reaches the service can change
    // one - a kiosk renders dashboards signed out, and the Text Area widget used to save itself
    // from wherever it was shown.
    public const string NotAllowedToEditMessage = "Only Admins and Managers can change dashboards.";

    // SaveDashboardAsync's failure when someone else saved the dashboard after this copy was
    // loaded. The designer recognises it and offers to save over their changes.
    public const string ChangedElsewhereMessage = "This dashboard was saved by someone else after you opened it.";

    // Organisation-wide rather than per-user, so it lives in the shared AppSettings key/value
    // table alongside "AutomationEngine.Enabled" instead of needing a column of its own. Writes go
    // through a read-then-upsert on this key, which keeps a single default without a second table.
    // AppSettings has no unique index on Key, so that is a convention this service holds to rather
    // than something the schema enforces - the same footing "AutomationEngine.Enabled" is on.
    private const string OrganisationDefaultDashboardSettingKey = "Dashboard.OrganisationDefaultDashboardId";

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly ISecurityService _securityService = securityService;

    private async Task<bool> CanEditDashboardsAsync() =>
        await _securityService.IsCurrentUserInRoleAsync("Admin")
        || await _securityService.IsCurrentUserInRoleAsync("Manager");

    public async Task<Result<IEnumerable<Dashboard>>> GetDashboardsAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<Dashboard> dashboards = await ctx.Dashboards
                .AsNoTracking()
                .TagWith("Active dashboards with their widgets, for the dashboards list")
                .TagWithCallSite()
                .Where(x => x.IsActive)
                .Include(x => x.Widgets.Where(w => w.IsActive))
                .OrderBy(x => x.Name)
                .ToListAsync();

            return Result<IEnumerable<Dashboard>>.Ok(dashboards);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<Dashboard>>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<Dashboard>>> GetDashboardSummariesAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<Dashboard> dashboards = await ctx.Dashboards
                .AsNoTracking()
                .TagWithCallSite()
                .Where(x => x.IsActive)
                .OrderBy(x => x.Name)
                .Select(x => new Dashboard
                {
                    Id = x.Id,
                    Name = x.Name,
                    Description = x.Description,
                    IsActive = x.IsActive,
                    CreateDate = x.CreateDate,
                    LastUpdateDate = x.LastUpdateDate
                })
                .TagWith("Active dashboard names and dates, without widgets, for pickers")
                .TagWithCallSite()
                .ToListAsync();

            return Result<IEnumerable<Dashboard>>.Ok(dashboards);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<Dashboard>>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<DashboardCard>>> GetDashboardCardsAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            var dashboards = await ctx.Dashboards
                .AsNoTracking()
                .TagWithCallSite()
                .Where(x => x.IsActive)
                .OrderBy(x => x.Name)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.Description,
                    x.LastUpdateDate,
                    Widgets = x.Widgets
                        .Where(w => w.IsActive)
                        .Select(w => new DashboardCardWidget(w.Type, w.GridX, w.GridY, w.GridW, w.GridH))
                        .ToList()
                })
                .TagWith("Active dashboards with widget layout, for the dashboard gallery cards")
                .TagWithCallSite()
                .ToListAsync();

            // A dashboard reaches a kiosk TV as the Dashboard parameter of a projection step,
            // stored as the dashboard's id in text.
            var uses = await ctx.Set<ProjectionProgramParameterValue>()
                .AsNoTracking()
                .TagWith("Projection steps that show a dashboard, to list where each is used")
                .TagWithCallSite()
                .Where(x => x.Parameter!.Name == ProjectionParameterNames.Dashboard
                    && x.Value != null
                    && x.ProjectionProgramStep!.IsActive
                    && x.ProjectionProgramStep.ProjectionProgram!.IsActive)
                .Select(x => new { x.Value, ProgramName = x.ProjectionProgramStep!.ProjectionProgram!.Name })
                .ToListAsync();

            Dictionary<string, List<string>> programsByDashboard = uses
                .GroupBy(x => x.Value!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(x => x.ProgramName).Distinct().OrderBy(n => n).ToList(), StringComparer.OrdinalIgnoreCase);

            List<DashboardCard> cards = [.. dashboards.Select(d => new DashboardCard(
                d.Id,
                d.Name,
                d.Description,
                d.LastUpdateDate,
                d.Widgets,
                programsByDashboard.GetValueOrDefault(d.Id.ToString()) ?? []))];

            return Result<IEnumerable<DashboardCard>>.Ok(cards);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<DashboardCard>>.Fail(ex.Message);
        }
    }

    public async Task<Result<Guid>> DuplicateDashboardAsync(Guid dashboardId)
    {
        try
        {
            if (!await CanEditDashboardsAsync())
            {
                return Result<Guid>.Fail(NotAllowedToEditMessage);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Dashboard? source = await ctx.Dashboards
                .AsNoTracking()
                .TagWith("The dashboard and its widgets to copy")
                .TagWithCallSite()
                .Include(x => x.Widgets.Where(w => w.IsActive))
                .FirstOrDefaultAsync(x => x.Id == dashboardId && x.IsActive);

            if (source is null)
            {
                return Result<Guid>.Fail("Dashboard not found.");
            }

            string name = $"{source.Name} (copy)";

            Dashboard copy = new()
            {
                Id = Guid.NewGuid(),
                Name = name.Length > 100 ? name[..100] : name,
                Description = source.Description,
                IsActive = true,
                CreateDate = DateTime.UtcNow,
                LastUpdateDate = DateTime.UtcNow,
                FitToScreen = source.FitToScreen,
                RowHeight = source.RowHeight
            };

            ctx.Dashboards.Add(copy);

            foreach (DashboardWidget widget in source.Widgets)
            {
                widget.Id = Guid.Empty;
                WhatsOnTodayWidget.StartOff(widget);
                ctx.DashboardWidgets.Add(CreateWidgetCopy(widget, copy.Id));
            }

            await ctx.SaveChangesAsync();

            return Result<Guid>.Ok(copy.Id);
        }
        catch (Exception ex)
        {
            return Result<Guid>.Fail(ex.Message);
        }
    }

    public async Task<Result<Dashboard>> GetDashboardAsync(Guid dashboardId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Dashboard? dashboard = await ctx.Dashboards
                .AsNoTracking()
                .TagWith("One active dashboard with its active widgets, for the viewer or editor")
                .TagWithCallSite()
                .Include(x => x.Widgets.Where(w => w.IsActive))
                .FirstOrDefaultAsync(x => x.Id == dashboardId && x.IsActive);

            if (dashboard is null)
            {
                return Result<Dashboard>.Fail("Dashboard not found.");
            }

            return Result<Dashboard>.Ok(dashboard);
        }
        catch (Exception ex)
        {
            return Result<Dashboard>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> DeleteDashboardAsync(Guid dashboardId)
    {
        try
        {
            if (!await CanEditDashboardsAsync())
            {
                return Result<bool>.Fail(NotAllowedToEditMessage);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Dashboard? dashboard = await ctx.Dashboards
                .TagWith("The dashboard being deleted, with its widgets")
                .TagWithCallSite()
                .Include(x => x.Widgets)
                .FirstOrDefaultAsync(x => x.Id == dashboardId);

            if (dashboard is null)
            {
                return Result<bool>.Fail("Dashboard not found.");
            }

            dashboard.IsActive = false;
            dashboard.LastUpdateDate = DateTime.UtcNow;

            foreach (DashboardWidget widget in dashboard.Widgets)
            {
                widget.IsActive = false;
            }

            // Unlike a per-user choice, a stale organisation default is unrecoverable from the UI:
            // the dashboards list only renders active dashboards, so there would be no row left to
            // click to clear it, while every inheriting user kept being bounced to the standard
            // home page. This is the only place that state can be reached from.
            AppSetting? organisationDefault = await ctx.AppSettings
                .TagWith("The organisation default dashboard setting, cleared if this one was the default")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Key == OrganisationDefaultDashboardSettingKey);

            if (organisationDefault?.Value == dashboardId.ToString())
            {
                organisationDefault.Value = string.Empty;
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result<bool>.Fail("The dashboard was modified by another operation. Please reload and try again.");
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<Guid>> CreateDashboardAsync(Dashboard dashboard)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dashboard.Name))
            {
                return Result<Guid>.Fail("Dashboard name is required.");
            }

            if (!await CanEditDashboardsAsync())
            {
                return Result<Guid>.Fail(NotAllowedToEditMessage);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Dashboard newDashboard = new()
            {
                Id = Guid.NewGuid(),
                Name = dashboard.Name.Trim(),
                Description = dashboard.Description?.Trim(),
                IsActive = true,
                CreateDate = DateTime.UtcNow,
                LastUpdateDate = DateTime.UtcNow,
                FitToScreen = dashboard.FitToScreen,
                RowHeight = ClampRowHeight(dashboard.RowHeight)
            };

            ctx.Dashboards.Add(newDashboard);

            // A dashboard made from a template starts with its widgets.
            foreach (DashboardWidget widget in dashboard.Widgets ?? [])
            {
                widget.Id = Guid.Empty;
                ctx.DashboardWidgets.Add(CreateWidgetCopy(widget, newDashboard.Id));
            }

            await ctx.SaveChangesAsync();

            return Result<Guid>.Ok(newDashboard.Id);
        }
        catch (Exception ex)
        {
            return Result<Guid>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SaveDashboardAsync(Dashboard dashboard, bool overwrite = false)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(dashboard);

            if (dashboard.Id == Guid.Empty)
            {
                return Result<bool>.Fail("Dashboard id is required.");
            }

            if (string.IsNullOrWhiteSpace(dashboard.Name))
            {
                return Result<bool>.Fail("Dashboard name is required.");
            }

            if (!await CanEditDashboardsAsync())
            {
                return Result<bool>.Fail(NotAllowedToEditMessage);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Dashboard? existingDashboard = await ctx.Dashboards
                .TagWith("The dashboard being saved, if it already exists")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == dashboard.Id && x.IsActive);

            // A deleted dashboard can't be saved back to life from a tab that still has it open.
            if (existingDashboard is null)
            {
                return Result<bool>.Fail("Dashboard not found. It may have been deleted.");
            }

            // LastUpdateDate is what the caller loaded. If the stored one has moved on, someone
            // saved in between, and saving now would silently throw their work away.
            if (!overwrite && existingDashboard.LastUpdateDate?.Ticks != dashboard.LastUpdateDate?.Ticks)
            {
                return Result<bool>.Fail(ChangedElsewhereMessage);
            }

            existingDashboard.Name = dashboard.Name.Trim();
            existingDashboard.Description = dashboard.Description?.Trim();
            existingDashboard.FitToScreen = dashboard.FitToScreen;
            existingDashboard.RowHeight = ClampRowHeight(dashboard.RowHeight);

            // Whole microseconds, which is what Postgres stores, so the value the caller keeps
            // below matches what it would read back on its next save.
            DateTime now = DateTime.UtcNow;
            existingDashboard.LastUpdateDate = new DateTime(now.Ticks - (now.Ticks % 10), DateTimeKind.Utc);

            List<DashboardWidget> incomingWidgets = dashboard.Widgets ?? [];
            List<DashboardWidget> existingWidgets = await ctx.DashboardWidgets
                .TagWith("The saved widgets of the dashboard, to match against the incoming ones")
                .TagWithCallSite()
                .Where(x => x.DashboardId == dashboard.Id)
                .ToListAsync();

            Dictionary<Guid, DashboardWidget> existingWidgetsById = existingWidgets
                .ToDictionary(x => x.Id, x => x);

            foreach (DashboardWidget incomingWidget in incomingWidgets)
            {
                if (incomingWidget.Id == Guid.Empty)
                {
                    incomingWidget.Id = Guid.NewGuid();
                }

                DashboardWidget? existingWidget = existingWidgetsById
                    .GetValueOrDefault(incomingWidget.Id);

                if (existingWidget is null)
                {
                    DashboardWidget newWidget = CreateWidgetCopy(incomingWidget, existingDashboard.Id);
                    await ctx.DashboardWidgets.AddAsync(newWidget);
                    continue;
                }

                if (existingWidget.GetType() != incomingWidget.GetType())
                {
                    return Result<bool>.Fail("Widget type mismatch.");
                }

                UpdateCommonMutableWidgetProperties(existingWidget, incomingWidget);
                UpdateTypeSpecificWidgetProperties(existingWidget, incomingWidget);

                // Being in the incoming list is what makes a widget active - the caller never sets
                // the flag, and the loop below is what deactivates anything left out.
                existingWidget.IsActive = true;
            }

            HashSet<Guid> incomingWidgetIds = incomingWidgets.Select(x => x.Id).ToHashSet();

            foreach (DashboardWidget existingWidget in existingWidgets)
            {
                if (!incomingWidgetIds.Contains(existingWidget.Id))
                {
                    existingWidget.IsActive = false;
                }
            }

            await ctx.SaveChangesAsync();

            // The caller's copy is now the saved one, so its next save isn't mistaken for a clash.
            dashboard.LastUpdateDate = existingDashboard.LastUpdateDate;

            return Result<bool>.Ok(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result<bool>.Fail("Dashboard was changed by another operation. Refresh and try saving again.");
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<DashboardWidget>> SaveWidgetAsync(DashboardWidget widget)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(widget);

            if (widget.Id == Guid.Empty)
            {
                return Result<DashboardWidget>.Fail("Widget id is required.");
            }

            if (!await CanEditDashboardsAsync())
            {
                return Result<DashboardWidget>.Fail(NotAllowedToEditMessage);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            DashboardWidget? existingWidget = await ctx.DashboardWidgets
                .TagWith("The widget being saved, if it already exists")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == widget.Id);

            if (existingWidget is null)
            {
                return Result<DashboardWidget>.Fail("Widget not found.");
            }

            // This saves a widget's configuration only. IsActive belongs to
            // SaveDashboardAsync/DeleteDashboardAsync (the soft-delete flag), and so does the
            // layout: copying the grid fields here used to save whatever half-finished layout was
            // on screen in the editor, without the rest of the dashboard.
            existingWidget.Title = widget.Title?.Trim();
            existingWidget.ShowConditionsJson = widget.ShowConditionsJson;
            existingWidget.ShowTitle = widget.ShowTitle;
            existingWidget.KioskAudience = widget.KioskAudience;
            existingWidget.UsableSignedOut = widget.UsableSignedOut;

            if (existingWidget.GetType() != widget.GetType())
            {
                return Result<DashboardWidget>.Fail("Widget type mismatch.");
            }

            switch (existingWidget)
            {
                case TextAreaWidget existingTextArea when widget is TextAreaWidget incomingTextArea:
                    CopyTextArea(existingTextArea, incomingTextArea);
                    break;

                case DigitalClockWidget existingClock when widget is DigitalClockWidget incomingClock:
                    existingClock.ShowDate = incomingClock.ShowDate;
                    existingClock.ShowMilliSeconds = incomingClock.ShowMilliSeconds;
                    existingClock.Is24HourFormat = incomingClock.Is24HourFormat;
                    break;
                case ClientZoneLaserScoreboardWidget existingScoreboard when widget is ClientZoneLaserScoreboardWidget incomingScoreboard:
                    existingScoreboard.ClientId = incomingScoreboard.ClientId;
                    break;
                case ClientZoneLaserGameStatusWidget existingLaserGameStatus when widget is ClientZoneLaserGameStatusWidget incomingLaserGameStatus:
                    existingLaserGameStatus.ShowCurrentGameStatus = incomingLaserGameStatus.ShowCurrentGameStatus;
                    existingLaserGameStatus.ShowTimeLeft = incomingLaserGameStatus.ShowTimeLeft;
                    existingLaserGameStatus.ShowGameHistory = incomingLaserGameStatus.ShowGameHistory;
                    existingLaserGameStatus.GameHistoryCount = ClientZoneLaserGameStatusWidget.ClampGameHistoryCount(incomingLaserGameStatus.GameHistoryCount);
                    existingLaserGameStatus.ClientId = incomingLaserGameStatus.ClientId;
                    break;
                case ButtonWidget existingButton when widget is ButtonWidget incomingButton:
                    existingButton.Label = incomingButton.Label;
                    existingButton.Appearance = incomingButton.Appearance;
                    existingButton.Icon = incomingButton.Icon;
                    existingButton.ActionType = incomingButton.ActionType;
                    existingButton.ClientId = incomingButton.ClientId;
                    existingButton.ProjectionProgramId = incomingButton.ProjectionProgramId;
                    existingButton.DisplayIndex = incomingButton.DisplayIndex;
                    existingButton.SkipToPreviousStep = incomingButton.SkipToPreviousStep;
                    existingButton.DmxSceneId = incomingButton.DmxSceneId;
                    existingButton.MomentarySeconds = incomingButton.MomentarySeconds;
                    existingButton.AutomationRuleId = incomingButton.AutomationRuleId;
                    break;
                case MusicPlaylistSelectorWidget existingPlaylistSelector when widget is MusicPlaylistSelectorWidget incomingPlaylistSelector:
                    existingPlaylistSelector.ClientId = incomingPlaylistSelector.ClientId;
                    break;
                case MusicTimelineWidget existingTimeline when widget is MusicTimelineWidget incomingTimeline:
                    existingTimeline.ClientId = incomingTimeline.ClientId;
                    existingTimeline.ShowSongTitle = incomingTimeline.ShowSongTitle;
                    existingTimeline.ShowVolumeAndEq = incomingTimeline.ShowVolumeAndEq;
                    break;
                case MusicBeatPulseWidget existingPulse when widget is MusicBeatPulseWidget incomingPulse:
                    existingPulse.ClientId = incomingPulse.ClientId;
                    existingPulse.Style = incomingPulse.Style;
                    existingPulse.ShowBpm = incomingPulse.ShowBpm;
                    break;
                case MusicScheduleTodayWidget existingSchedule when widget is MusicScheduleTodayWidget incomingSchedule:
                    existingSchedule.LocationId = incomingSchedule.LocationId;
                    break;
                case MusicKiosksOverviewWidget existingOverview when widget is MusicKiosksOverviewWidget incomingOverview:
                    existingOverview.LocationId = incomingOverview.LocationId;
                    existingOverview.ShowMasterButtons = incomingOverview.ShowMasterButtons;
                    existingOverview.ShowVolume = incomingOverview.ShowVolume;
                    break;
                case AudioClipSoundboardWidget existingBoard when widget is AudioClipSoundboardWidget incomingBoard:
                    CopySoundboard(incomingBoard, existingBoard);
                    break;
                case LightingScenesWidget existingScenes when widget is LightingScenesWidget incomingScenes:
                    CopyLightingScenes(incomingScenes, existingScenes);
                    break;
                case MusicSongSearchWidget existingSearch when widget is MusicSongSearchWidget incomingSearch:
                    existingSearch.ClientId = incomingSearch.ClientId;
                    existingSearch.PlaylistId = incomingSearch.PlaylistId;
                    existingSearch.AllowOnKioskScreens = incomingSearch.AllowOnKioskScreens;
                    break;
                case MusicUpNextWidget existingUpNext when widget is MusicUpNextWidget incomingUpNext:
                    existingUpNext.ClientId = incomingUpNext.ClientId;
                    existingUpNext.MaxItems = ClampUpNextItems(incomingUpNext.MaxItems);
                    existingUpNext.ShowPendingPlaylist = incomingUpNext.ShowPendingPlaylist;
                    break;
                case AutomationRuleStatusWidget existingRuleStatus when widget is AutomationRuleStatusWidget incomingRuleStatus:
                    existingRuleStatus.AutomationRuleId = incomingRuleStatus.AutomationRuleId;
                    break;
                case KioskHealthWidget existingKioskHealth when widget is KioskHealthWidget incomingKioskHealth:
                    existingKioskHealth.OnlyShowOffline = incomingKioskHealth.OnlyShowOffline;
                    break;
                case OperationsAlertsWidget existingAlerts when widget is OperationsAlertsWidget incomingAlerts:
                    existingAlerts.AlertMinimumSeverity = incomingAlerts.AlertMinimumSeverity;
                    existingAlerts.AlertOnlyUnacknowledged = incomingAlerts.AlertOnlyUnacknowledged;
                    break;
                case ChecklistsTodayWidget existingChecklists when widget is ChecklistsTodayWidget incomingChecklists:
                    existingChecklists.ChecklistsHideComplete = incomingChecklists.ChecklistsHideComplete;
                    break;
                case ChecklistCardWidget existingCard when widget is ChecklistCardWidget incomingCard:
                    existingCard.ChecklistCardChecklistId = incomingCard.ChecklistCardChecklistId;
                    existingCard.ChecklistCardAllowKioskTicking = incomingCard.ChecklistCardAllowKioskTicking;
                    existingCard.ChecklistCardHideWhenDone = incomingCard.ChecklistCardHideWhenDone;
                    break;
                case LaserArenaScreenWidget existingArena when widget is LaserArenaScreenWidget incomingArena:
                    existingArena.ClientId = incomingArena.ClientId;
                    existingArena.Period = incomingArena.Period;
                    existingArena.ShowParties = incomingArena.ShowParties;
                    break;
                case HallOfFameWidget existingHallOfFame when widget is HallOfFameWidget incomingHallOfFame:
                    existingHallOfFame.Period = incomingHallOfFame.Period;
                    existingHallOfFame.ShowTopScore = incomingHallOfFame.ShowTopScore;
                    existingHallOfFame.ShowBestAccuracy = incomingHallOfFame.ShowBestAccuracy;
                    existingHallOfFame.ShowBestTeam = incomingHallOfFame.ShowBestTeam;
                    existingHallOfFame.ClientId = incomingHallOfFame.ClientId;
                    break;
                case MyTrainingWidget existingMyTraining when widget is MyTrainingWidget incomingMyTraining:
                    existingMyTraining.IncludeCompleted = incomingMyTraining.IncludeCompleted;
                    existingMyTraining.MaxItems = incomingMyTraining.MaxItems;
                    break;
                case ProjectionStatusWidget existingProjectionStatus when widget is ProjectionStatusWidget incomingProjectionStatus:
                    existingProjectionStatus.ClientId = incomingProjectionStatus.ClientId;
                    existingProjectionStatus.DisplayIndex = incomingProjectionStatus.DisplayIndex;
                    existingProjectionStatus.ShowControls = incomingProjectionStatus.ShowControls;
                    break;
                case LiveCaptureWidget existingLiveCapture when widget is LiveCaptureWidget incomingLiveCapture:
                    existingLiveCapture.ClientId = incomingLiveCapture.ClientId;
                    existingLiveCapture.DeviceName = incomingLiveCapture.DeviceName;
                    existingLiveCapture.EnableAudio = incomingLiveCapture.EnableAudio;
                    existingLiveCapture.FillTile = incomingLiveCapture.FillTile;
                    break;
                case AnnouncementsWidget existingAnnouncements when widget is AnnouncementsWidget incomingAnnouncements:
                    existingAnnouncements.MaxItems = incomingAnnouncements.MaxItems;
                    existingAnnouncements.LocationId = incomingAnnouncements.LocationId;
                    break;
                case MyShiftsWidget existingMyShifts when widget is MyShiftsWidget incomingMyShifts:
                    existingMyShifts.MaxItems = incomingMyShifts.MaxItems;
                    existingMyShifts.DaysAhead = incomingMyShifts.DaysAhead;
                    existingMyShifts.ShowTimeOff = incomingMyShifts.ShowTimeOff;
                    break;
                case WhoIsOnTodayWidget existingWhoIsOn when widget is WhoIsOnTodayWidget incomingWhoIsOn:
                    existingWhoIsOn.LocationId = incomingWhoIsOn.LocationId;
                    existingWhoIsOn.ShowClockStatus = incomingWhoIsOn.ShowClockStatus;
                    break;
                case PendingTimeOffWidget existingPending when widget is PendingTimeOffWidget incomingPending:
                    existingPending.MaxItems = incomingPending.MaxItems;
                    break;
                case ComplianceSummaryWidget existingCompliance when widget is ComplianceSummaryWidget incomingCompliance:
                    existingCompliance.MaxItems = incomingCompliance.MaxItems;
                    existingCompliance.ExpiryWindowDays = incomingCompliance.ExpiryWindowDays;
                    existingCompliance.LocationId = incomingCompliance.LocationId;
                    break;
                case DemandStaffingWidget existingDemand when widget is DemandStaffingWidget incomingDemand:
                    existingDemand.RangeDays = incomingDemand.RangeDays;
                    existingDemand.LocationId = incomingDemand.LocationId;
                    break;
                case PartyDayWidget existingPartyDay when widget is PartyDayWidget incomingPartyDay:
                    existingPartyDay.LocationId = incomingPartyDay.LocationId;
                    existingPartyDay.ShowTimeline = incomingPartyDay.ShowTimeline;
                    existingPartyDay.ShowNames = incomingPartyDay.ShowNames;
                    existingPartyDay.ShowAllergies = incomingPartyDay.ShowAllergies;
                    break;
                case WhatsOnTodayWidget existingWhatsOn when widget is WhatsOnTodayWidget incomingWhatsOn:
                    existingWhatsOn.MaxItems = incomingWhatsOn.MaxItems;
                    existingWhatsOn.LocationId = incomingWhatsOn.LocationId;
                    existingWhatsOn.ShowNames = incomingWhatsOn.ShowNames;
                    break;
            }

            Dashboard? parentDashboard = await ctx.Dashboards
                .TagWith("The dashboard a saved widget belongs to, to update its last edited date")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == existingWidget.DashboardId);

            if (parentDashboard is not null)
            {
                parentDashboard.LastUpdateDate = DateTime.UtcNow;
            }

            await ctx.SaveChangesAsync();

            return Result<DashboardWidget>.Ok(existingWidget);
        }
        catch (Exception ex)
        {
            return Result<DashboardWidget>.Fail(ex.Message);
        }
    }

    public async Task<Result<Guid?>> GetDefaultDashboardIdAsync(string userId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Result<Guid?>.Fail("User id is required.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // Deliberately returns the stored id without validating it. A dashboard that has
            // since been deactivated still comes back here so the caller can tell that apart
            // from "never chose one" and explain the fallback to the user.
            Guid? defaultDashboardId = await ctx.Users
                .AsNoTracking()
                .TagWith("A user's chosen default dashboard")
                .TagWithCallSite()
                .Where(x => x.Id == userId)
                .Select(x => x.DefaultDashboardId)
                .FirstOrDefaultAsync();

            return Result<Guid?>.Ok(defaultDashboardId);
        }
        catch (Exception ex)
        {
            return Result<Guid?>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetDefaultDashboardIdAsync(string userId, Guid? dashboardId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Result<bool>.Fail("User id is required.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            if (dashboardId is Guid targetDashboardId)
            {
                bool dashboardIsUsable = await ctx.Dashboards
                    .AsNoTracking()
                    .TagWith("Whether the dashboard chosen as a user's default is active")
                    .TagWithCallSite()
                    .AnyAsync(x => x.Id == targetDashboardId && x.IsActive);

                if (!dashboardIsUsable)
                {
                    return Result<bool>.Fail("Dashboard not found.");
                }
            }

            UserProfile? user = await ctx.Users
                .TagWith("The user whose default dashboard is being set")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == userId);

            if (user is null)
            {
                return Result<bool>.Fail("User not found.");
            }

            user.DefaultDashboardId = dashboardId;

            // Picking a dashboard implicitly withdraws an earlier "always give me the standard
            // home page" choice - otherwise the flag would keep overriding the new selection.
            if (dashboardId is not null)
            {
                user.UseStandardHomePage = false;
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetUseStandardHomePageAsync(string userId, bool useStandardHomePage)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Result<bool>.Fail("User id is required.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            UserProfile? user = await ctx.Users
                .TagWith("The user whose standard home page choice is being set")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == userId);

            if (user is null)
            {
                return Result<bool>.Fail("User not found.");
            }

            user.UseStandardHomePage = useStandardHomePage;

            // Asking for the standard home page and having a dashboard of your own are mutually
            // exclusive; a stale id left behind here would come back the moment the flag cleared.
            if (useStandardHomePage)
            {
                user.DefaultDashboardId = null;
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<Guid?>> GetOrganisationDefaultDashboardIdAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            string? storedValue = await ctx.AppSettings
                .AsNoTracking()
                .TagWith("The stored organisation default dashboard id")
                .TagWithCallSite()
                .Where(x => x.Key == OrganisationDefaultDashboardSettingKey)
                .Select(x => x.Value)
                .FirstOrDefaultAsync();

            // Clearing the default blanks the value rather than deleting the row, so a missing
            // row and an empty one both have to read as "no organisation default".
            return Result<Guid?>.Ok(Guid.TryParse(storedValue, out Guid dashboardId) ? dashboardId : null);
        }
        catch (Exception ex)
        {
            return Result<Guid?>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetOrganisationDefaultDashboardIdAsync(Guid? dashboardId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            if (dashboardId is Guid targetDashboardId)
            {
                bool dashboardIsUsable = await ctx.Dashboards
                    .AsNoTracking()
                    .TagWith("Whether the dashboard chosen as the organisation default is active")
                    .TagWithCallSite()
                    .AnyAsync(x => x.Id == targetDashboardId && x.IsActive);

                if (!dashboardIsUsable)
                {
                    return Result<bool>.Fail("Dashboard not found.");
                }
            }

            AppSetting? setting = await ctx.AppSettings
                .TagWith("The organisation default dashboard setting, to save the new choice")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Key == OrganisationDefaultDashboardSettingKey);

            string value = dashboardId?.ToString() ?? string.Empty;

            if (setting is null)
            {
                ctx.AppSettings.Add(new AppSetting
                {
                    Id = Guid.NewGuid(),
                    Key = OrganisationDefaultDashboardSettingKey,
                    Value = value,
                    CreateDate = DateTime.UtcNow
                });
            }
            else
            {
                setting.Value = value;
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<HomeScreenDashboardSelection>> GetHomeScreenDashboardAsync(string userId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Result<HomeScreenDashboardSelection>.Fail("User id is required.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            UserProfile? user = await ctx.Users
                .AsNoTracking()
                .TagWith("The user's home page settings, to pick their home screen dashboard")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == userId);

            if (user is null)
            {
                return Result<HomeScreenDashboardSelection>.Fail("User not found.");
            }

            // An explicit "give me the standard home page" beats an organisation default. Without
            // this the admin's choice would be impossible for an individual to opt out of.
            if (user.UseStandardHomePage)
            {
                return Result<HomeScreenDashboardSelection>.Ok(new HomeScreenDashboardSelection());
            }

            bool personalDashboardUnavailable = false;

            if (user.DefaultDashboardId is Guid ownDashboardId)
            {
                if (await IsDashboardUsableAsync(ctx, ownDashboardId))
                {
                    return Result<HomeScreenDashboardSelection>.Ok(new HomeScreenDashboardSelection
                    {
                        DashboardId = ownDashboardId
                    });
                }

                // A choice pointing at a deleted dashboard is no longer a choice, so it falls
                // through to the organisation default rather than skipping straight past it to
                // the standard home page.
                personalDashboardUnavailable = true;
            }

            Result<Guid?> organisationDefault = await GetOrganisationDefaultDashboardIdAsync();

            if (!organisationDefault.IsSuccess)
            {
                return Result<HomeScreenDashboardSelection>.Fail(organisationDefault.Error ?? "Failed to read the organisation home screen.");
            }

            // Deleting a dashboard clears it as the organisation default, so a stale id here means
            // the row was changed outside the app. Checked anyway rather than trusted, since the
            // cost is one indexed lookup and the alternative is an empty home screen.
            bool organisationDashboardIsUsable = organisationDefault.Data is Guid organisationDashboardId
                && await IsDashboardUsableAsync(ctx, organisationDashboardId);

            return Result<HomeScreenDashboardSelection>.Ok(new HomeScreenDashboardSelection
            {
                DashboardId = organisationDashboardIsUsable ? organisationDefault.Data : null,
                IsOrganisationDefault = organisationDashboardIsUsable,
                PersonalDashboardUnavailable = personalDashboardUnavailable
            });
        }
        catch (Exception ex)
        {
            return Result<HomeScreenDashboardSelection>.Fail(ex.Message);
        }
    }

    private static Task<bool> IsDashboardUsableAsync(ApplicationDbContext ctx, Guid dashboardId)
    {
        return ctx.Dashboards
            .AsNoTracking()
            .TagWith("Whether a dashboard exists and is active")
            .TagWithCallSite()
            .AnyAsync(x => x.Id == dashboardId && x.IsActive);
    }

    private static DashboardWidget CreateWidgetCopy(DashboardWidget widget, Guid dashboardId)
    {
        DashboardWidget copy = widget switch
        {
            TextAreaWidget textAreaWidget => new TextAreaWidget
            {
                Content = textAreaWidget.Content,
                EditableOnKiosk = textAreaWidget.EditableOnKiosk,
                KioskAutoSave = textAreaWidget.KioskAutoSave
            },
            DigitalClockWidget clockWidget => new DigitalClockWidget
            {
                ShowDate = clockWidget.ShowDate,
                ShowMilliSeconds = clockWidget.ShowMilliSeconds,
                Is24HourFormat = clockWidget.Is24HourFormat
            },
            ClientZoneLaserGameStatusWidget laserGameStatusWidget => new ClientZoneLaserGameStatusWidget
            {
                ShowCurrentGameStatus = laserGameStatusWidget.ShowCurrentGameStatus,
                ShowTimeLeft = laserGameStatusWidget.ShowTimeLeft,
                ShowGameHistory = laserGameStatusWidget.ShowGameHistory,
                GameHistoryCount = ClientZoneLaserGameStatusWidget.ClampGameHistoryCount(laserGameStatusWidget.GameHistoryCount),
                ClientId = laserGameStatusWidget.ClientId
            },
            ClientZoneLaserScoreboardWidget scoreboardWidget => new ClientZoneLaserScoreboardWidget
            {
                ClientId = scoreboardWidget.ClientId
            },
            ButtonWidget buttonWidget => new ButtonWidget
            {
                Label = buttonWidget.Label,
                Appearance = buttonWidget.Appearance,
                Icon = buttonWidget.Icon,
                ActionType = buttonWidget.ActionType,
                ClientId = buttonWidget.ClientId,
                ProjectionProgramId = buttonWidget.ProjectionProgramId,
                DisplayIndex = buttonWidget.DisplayIndex,
                SkipToPreviousStep = buttonWidget.SkipToPreviousStep,
                DmxSceneId = buttonWidget.DmxSceneId,
                MomentarySeconds = buttonWidget.MomentarySeconds,
                AutomationRuleId = buttonWidget.AutomationRuleId
            },
            MusicPlaylistSelectorWidget playlistSelectorWidget => new MusicPlaylistSelectorWidget
            {
                ClientId = playlistSelectorWidget.ClientId
            },
            MusicTimelineWidget timelineWidget => new MusicTimelineWidget
            {
                ClientId = timelineWidget.ClientId,
                ShowSongTitle = timelineWidget.ShowSongTitle,
                ShowVolumeAndEq = timelineWidget.ShowVolumeAndEq
            },
            AudioClipSoundboardWidget boardWidget => CopySoundboard(boardWidget, new AudioClipSoundboardWidget()),
            LightingScenesWidget scenesWidget => CopyLightingScenes(scenesWidget, new LightingScenesWidget()),
            MusicScheduleTodayWidget scheduleWidget => new MusicScheduleTodayWidget { LocationId = scheduleWidget.LocationId },
            MusicBeatPulseWidget pulseWidget => new MusicBeatPulseWidget
            {
                ClientId = pulseWidget.ClientId,
                Style = pulseWidget.Style,
                ShowBpm = pulseWidget.ShowBpm
            },
            MusicKiosksOverviewWidget overviewWidget => new MusicKiosksOverviewWidget
            {
                LocationId = overviewWidget.LocationId,
                ShowMasterButtons = overviewWidget.ShowMasterButtons,
                ShowVolume = overviewWidget.ShowVolume
            },
            MusicSongSearchWidget searchWidget => new MusicSongSearchWidget
            {
                ClientId = searchWidget.ClientId,
                PlaylistId = searchWidget.PlaylistId,
                AllowOnKioskScreens = searchWidget.AllowOnKioskScreens
            },
            MusicUpNextWidget upNextWidget => new MusicUpNextWidget
            {
                ClientId = upNextWidget.ClientId,
                MaxItems = ClampUpNextItems(upNextWidget.MaxItems),
                ShowPendingPlaylist = upNextWidget.ShowPendingPlaylist
            },
            AutomationRuleStatusWidget ruleStatusWidget => new AutomationRuleStatusWidget
            {
                AutomationRuleId = ruleStatusWidget.AutomationRuleId
            },
            KioskHealthWidget kioskHealthWidget => new KioskHealthWidget
            {
                OnlyShowOffline = kioskHealthWidget.OnlyShowOffline
            },
            OperationsAlertsWidget alertsWidget => new OperationsAlertsWidget
            {
                AlertMinimumSeverity = alertsWidget.AlertMinimumSeverity,
                AlertOnlyUnacknowledged = alertsWidget.AlertOnlyUnacknowledged
            },
            ChecklistsTodayWidget checklistsWidget => new ChecklistsTodayWidget
            {
                ChecklistsHideComplete = checklistsWidget.ChecklistsHideComplete
            },
            ChecklistCardWidget cardWidget => new ChecklistCardWidget
            {
                ChecklistCardChecklistId = cardWidget.ChecklistCardChecklistId,
                ChecklistCardAllowKioskTicking = cardWidget.ChecklistCardAllowKioskTicking,
                ChecklistCardHideWhenDone = cardWidget.ChecklistCardHideWhenDone
            },
            LaserArenaScreenWidget arenaWidget => new LaserArenaScreenWidget
            {
                ClientId = arenaWidget.ClientId,
                Period = arenaWidget.Period,
                ShowParties = arenaWidget.ShowParties
            },
            HallOfFameWidget hallOfFameWidget => new HallOfFameWidget
            {
                Period = hallOfFameWidget.Period,
                ShowTopScore = hallOfFameWidget.ShowTopScore,
                ShowBestAccuracy = hallOfFameWidget.ShowBestAccuracy,
                ShowBestTeam = hallOfFameWidget.ShowBestTeam,
                ClientId = hallOfFameWidget.ClientId
            },
            MyTrainingWidget myTrainingWidget => new MyTrainingWidget
            {
                IncludeCompleted = myTrainingWidget.IncludeCompleted,
                MaxItems = myTrainingWidget.MaxItems
            },
            // No configurable properties - the greeting is derived from the clock and the
            // signed-in user - but the case is still required, or the switch below throws and
            // the whole dashboard save fails.
            GreetingWidget => new GreetingWidget(),
            ProjectionStatusWidget projectionStatusWidget => new ProjectionStatusWidget
            {
                ClientId = projectionStatusWidget.ClientId,
                DisplayIndex = projectionStatusWidget.DisplayIndex,
                ShowControls = projectionStatusWidget.ShowControls
            },
            LiveCaptureWidget liveCaptureWidget => new LiveCaptureWidget
            {
                ClientId = liveCaptureWidget.ClientId,
                DeviceName = liveCaptureWidget.DeviceName,
                EnableAudio = liveCaptureWidget.EnableAudio,
                FillTile = liveCaptureWidget.FillTile
            },
            AnnouncementsWidget announcementsWidget => new AnnouncementsWidget
            {
                MaxItems = announcementsWidget.MaxItems,
                LocationId = announcementsWidget.LocationId
            },
            MyShiftsWidget myShiftsWidget => new MyShiftsWidget
            {
                MaxItems = myShiftsWidget.MaxItems,
                DaysAhead = myShiftsWidget.DaysAhead,
                ShowTimeOff = myShiftsWidget.ShowTimeOff
            },
            WhoIsOnTodayWidget whoIsOnWidget => new WhoIsOnTodayWidget
            {
                LocationId = whoIsOnWidget.LocationId,
                ShowClockStatus = whoIsOnWidget.ShowClockStatus
            },
            PendingTimeOffWidget pendingWidget => new PendingTimeOffWidget
            {
                MaxItems = pendingWidget.MaxItems
            },
            ComplianceSummaryWidget complianceWidget => new ComplianceSummaryWidget
            {
                MaxItems = complianceWidget.MaxItems,
                ExpiryWindowDays = complianceWidget.ExpiryWindowDays,
                LocationId = complianceWidget.LocationId
            },
            DemandStaffingWidget demandWidget => new DemandStaffingWidget
            {
                RangeDays = demandWidget.RangeDays,
                LocationId = demandWidget.LocationId
            },
            PartyDayWidget partyDayWidget => new PartyDayWidget
            {
                LocationId = partyDayWidget.LocationId,
                ShowTimeline = partyDayWidget.ShowTimeline,
                ShowNames = partyDayWidget.ShowNames,
                ShowAllergies = partyDayWidget.ShowAllergies
            },
            WhatsOnTodayWidget whatsOnWidget => new WhatsOnTodayWidget
            {
                MaxItems = whatsOnWidget.MaxItems,
                LocationId = whatsOnWidget.LocationId,
                ShowNames = whatsOnWidget.ShowNames
            },
            _ => throw new InvalidOperationException("Unsupported widget type.")
        };

        copy.Id = widget.Id == Guid.Empty ? Guid.NewGuid() : widget.Id;
        copy.Type = widget.Type;
        UpdateCommonMutableWidgetProperties(copy, widget);
        copy.DashboardId = dashboardId;
        copy.IsActive = true;
        copy.ShowConditionsJson = widget.ShowConditionsJson;

        return copy;
    }

    private static void UpdateCommonMutableWidgetProperties(DashboardWidget target, DashboardWidget source)
    {
        target.ShowConditionsJson = source.ShowConditionsJson;
        target.Title = source.Title?.Trim();
        target.ShowTitle = source.ShowTitle;
        target.GridX = source.GridX;
        target.GridY = source.GridY;
        target.GridW = source.GridW;
        target.GridH = source.GridH;
        target.HideOnPhone = source.HideOnPhone;
        target.KioskAudience = source.KioskAudience;
        target.UsableSignedOut = source.UsableSignedOut;
        target.PhoneOrder = source.PhoneOrder;
    }

    private static int ClampRowHeight(int rowHeight) =>
        rowHeight <= 0 ? Dashboard.DefaultRowHeight : Math.Clamp(rowHeight, Dashboard.MinRowHeight, Dashboard.MaxRowHeight);

    // Text a kiosk can edit belongs to the kiosk: once the stored widget is kiosk-editable (and
    // stays so), whatever the editor sends is the text as it was when the editor loaded, so
    // copying it would throw away anything typed on the kiosk since. Turning the setting on or
    // off still saves the editor's text.
    private static void CopyTextArea(TextAreaWidget target, TextAreaWidget source)
    {
        if (!(target.EditableOnKiosk && source.EditableOnKiosk))
        {
            target.Content = source.Content;
        }

        target.EditableOnKiosk = source.EditableOnKiosk;
        target.KioskAutoSave = source.KioskAutoSave;
    }

    private static void UpdateTypeSpecificWidgetProperties(DashboardWidget target, DashboardWidget source)
    {
        if (target is TextAreaWidget targetTextArea && source is TextAreaWidget sourceTextArea)
        {
            CopyTextArea(targetTextArea, sourceTextArea);
            return;
        }

        if (target is DigitalClockWidget targetClock && source is DigitalClockWidget sourceClock)
        {
            targetClock.ShowDate = sourceClock.ShowDate;
            targetClock.ShowMilliSeconds = sourceClock.ShowMilliSeconds;
            targetClock.Is24HourFormat = sourceClock.Is24HourFormat;
        }

        if (target is ClientZoneLaserGameStatusWidget targetLaserGameStatus && source is ClientZoneLaserGameStatusWidget sourceLaserGameStatus)
        {
            targetLaserGameStatus.ShowCurrentGameStatus = sourceLaserGameStatus.ShowCurrentGameStatus;
            targetLaserGameStatus.ShowTimeLeft = sourceLaserGameStatus.ShowTimeLeft;
            targetLaserGameStatus.ShowGameHistory = sourceLaserGameStatus.ShowGameHistory;
            targetLaserGameStatus.GameHistoryCount = ClientZoneLaserGameStatusWidget.ClampGameHistoryCount(sourceLaserGameStatus.GameHistoryCount);
            targetLaserGameStatus.ClientId = sourceLaserGameStatus.ClientId;
        }

        if (target is ClientZoneLaserScoreboardWidget targetScoreboard && source is ClientZoneLaserScoreboardWidget sourceScoreboard)
        {
            targetScoreboard.ClientId = sourceScoreboard.ClientId;
        }

        if (target is ButtonWidget targetButton && source is ButtonWidget sourceButton)
        {
            targetButton.Label = sourceButton.Label;
            targetButton.Appearance = sourceButton.Appearance;
            targetButton.Icon = sourceButton.Icon;
            targetButton.ActionType = sourceButton.ActionType;
            targetButton.ClientId = sourceButton.ClientId;
            targetButton.ProjectionProgramId = sourceButton.ProjectionProgramId;
            targetButton.DisplayIndex = sourceButton.DisplayIndex;
            targetButton.SkipToPreviousStep = sourceButton.SkipToPreviousStep;
            targetButton.DmxSceneId = sourceButton.DmxSceneId;
            targetButton.MomentarySeconds = sourceButton.MomentarySeconds;
            targetButton.AutomationRuleId = sourceButton.AutomationRuleId;
        }

        if (target is MusicPlaylistSelectorWidget targetPlaylistSelector && source is MusicPlaylistSelectorWidget sourcePlaylistSelector)
        {
            targetPlaylistSelector.ClientId = sourcePlaylistSelector.ClientId;
        }

        if (target is MusicTimelineWidget targetTimeline && source is MusicTimelineWidget sourceTimeline)
        {
            targetTimeline.ClientId = sourceTimeline.ClientId;
            targetTimeline.ShowSongTitle = sourceTimeline.ShowSongTitle;
            targetTimeline.ShowVolumeAndEq = sourceTimeline.ShowVolumeAndEq;
        }

        if (target is MusicBeatPulseWidget targetPulse && source is MusicBeatPulseWidget sourcePulse)
        {
            targetPulse.ClientId = sourcePulse.ClientId;
            targetPulse.Style = sourcePulse.Style;
            targetPulse.ShowBpm = sourcePulse.ShowBpm;
        }

        if (target is MusicScheduleTodayWidget targetSchedule && source is MusicScheduleTodayWidget sourceSchedule)
        {
            targetSchedule.LocationId = sourceSchedule.LocationId;
        }

        if (target is MusicKiosksOverviewWidget targetOverview && source is MusicKiosksOverviewWidget sourceOverview)
        {
            targetOverview.LocationId = sourceOverview.LocationId;
            targetOverview.ShowMasterButtons = sourceOverview.ShowMasterButtons;
            targetOverview.ShowVolume = sourceOverview.ShowVolume;
        }

        if (target is AudioClipSoundboardWidget targetBoard && source is AudioClipSoundboardWidget sourceBoard)
        {
            CopySoundboard(sourceBoard, targetBoard);
        }

        if (target is LightingScenesWidget targetScenes && source is LightingScenesWidget sourceScenes)
        {
            CopyLightingScenes(sourceScenes, targetScenes);
        }

        if (target is MusicSongSearchWidget targetSearch && source is MusicSongSearchWidget sourceSearch)
        {
            targetSearch.ClientId = sourceSearch.ClientId;
            targetSearch.PlaylistId = sourceSearch.PlaylistId;
            targetSearch.AllowOnKioskScreens = sourceSearch.AllowOnKioskScreens;
        }

        if (target is MusicUpNextWidget targetUpNext && source is MusicUpNextWidget sourceUpNext)
        {
            targetUpNext.ClientId = sourceUpNext.ClientId;
            targetUpNext.MaxItems = ClampUpNextItems(sourceUpNext.MaxItems);
            targetUpNext.ShowPendingPlaylist = sourceUpNext.ShowPendingPlaylist;
        }

        if (target is AutomationRuleStatusWidget targetRuleStatus && source is AutomationRuleStatusWidget sourceRuleStatus)
        {
            targetRuleStatus.AutomationRuleId = sourceRuleStatus.AutomationRuleId;
            return;
        }

        if (target is KioskHealthWidget targetKioskHealth && source is KioskHealthWidget sourceKioskHealth)
        {
            targetKioskHealth.OnlyShowOffline = sourceKioskHealth.OnlyShowOffline;
            return;
        }

        if (target is OperationsAlertsWidget targetAlerts && source is OperationsAlertsWidget sourceAlerts)
        {
            targetAlerts.AlertMinimumSeverity = sourceAlerts.AlertMinimumSeverity;
            targetAlerts.AlertOnlyUnacknowledged = sourceAlerts.AlertOnlyUnacknowledged;
            return;
        }

        if (target is ChecklistsTodayWidget targetChecklists && source is ChecklistsTodayWidget sourceChecklists)
        {
            targetChecklists.ChecklistsHideComplete = sourceChecklists.ChecklistsHideComplete;
            return;
        }

        if (target is ChecklistCardWidget targetCard && source is ChecklistCardWidget sourceCard)
        {
            targetCard.ChecklistCardChecklistId = sourceCard.ChecklistCardChecklistId;
            targetCard.ChecklistCardAllowKioskTicking = sourceCard.ChecklistCardAllowKioskTicking;
            targetCard.ChecklistCardHideWhenDone = sourceCard.ChecklistCardHideWhenDone;
            return;
        }

        if (target is LaserArenaScreenWidget targetArena && source is LaserArenaScreenWidget sourceArena)
        {
            targetArena.ClientId = sourceArena.ClientId;
            targetArena.Period = sourceArena.Period;
            targetArena.ShowParties = sourceArena.ShowParties;
            return;
        }

        if (target is HallOfFameWidget targetHallOfFame && source is HallOfFameWidget sourceHallOfFame)
        {
            targetHallOfFame.Period = sourceHallOfFame.Period;
            targetHallOfFame.ShowTopScore = sourceHallOfFame.ShowTopScore;
            targetHallOfFame.ShowBestAccuracy = sourceHallOfFame.ShowBestAccuracy;
            targetHallOfFame.ShowBestTeam = sourceHallOfFame.ShowBestTeam;
            targetHallOfFame.ClientId = sourceHallOfFame.ClientId;
            return;
        }

        if (target is MyTrainingWidget targetMyTraining && source is MyTrainingWidget sourceMyTraining)
        {
            targetMyTraining.IncludeCompleted = sourceMyTraining.IncludeCompleted;
            targetMyTraining.MaxItems = sourceMyTraining.MaxItems;
            return;
        }

        if (target is AnnouncementsWidget targetAnnouncements && source is AnnouncementsWidget sourceAnnouncements)
        {
            targetAnnouncements.MaxItems = sourceAnnouncements.MaxItems;
            targetAnnouncements.LocationId = sourceAnnouncements.LocationId;
        }

        if (target is MyShiftsWidget targetMyShifts && source is MyShiftsWidget sourceMyShifts)
        {
            targetMyShifts.MaxItems = sourceMyShifts.MaxItems;
            targetMyShifts.DaysAhead = sourceMyShifts.DaysAhead;
            targetMyShifts.ShowTimeOff = sourceMyShifts.ShowTimeOff;
        }

        if (target is WhoIsOnTodayWidget targetWhoIsOn && source is WhoIsOnTodayWidget sourceWhoIsOn)
        {
            targetWhoIsOn.LocationId = sourceWhoIsOn.LocationId;
            targetWhoIsOn.ShowClockStatus = sourceWhoIsOn.ShowClockStatus;
        }

        if (target is PendingTimeOffWidget targetPending && source is PendingTimeOffWidget sourcePending)
        {
            targetPending.MaxItems = sourcePending.MaxItems;
        }

        if (target is ComplianceSummaryWidget targetCompliance && source is ComplianceSummaryWidget sourceCompliance)
        {
            targetCompliance.MaxItems = sourceCompliance.MaxItems;
            targetCompliance.ExpiryWindowDays = sourceCompliance.ExpiryWindowDays;
            targetCompliance.LocationId = sourceCompliance.LocationId;
        }

        if (target is DemandStaffingWidget targetDemand && source is DemandStaffingWidget sourceDemand)
        {
            targetDemand.RangeDays = sourceDemand.RangeDays;
            targetDemand.LocationId = sourceDemand.LocationId;
        }

        if (target is PartyDayWidget targetPartyDay && source is PartyDayWidget sourcePartyDay)
        {
            targetPartyDay.LocationId = sourcePartyDay.LocationId;
            targetPartyDay.ShowTimeline = sourcePartyDay.ShowTimeline;
            targetPartyDay.ShowNames = sourcePartyDay.ShowNames;
            targetPartyDay.ShowAllergies = sourcePartyDay.ShowAllergies;
            return;
        }

        if (target is WhatsOnTodayWidget targetWhatsOn && source is WhatsOnTodayWidget sourceWhatsOn)
        {
            targetWhatsOn.MaxItems = sourceWhatsOn.MaxItems;
            targetWhatsOn.LocationId = sourceWhatsOn.LocationId;
            targetWhatsOn.ShowNames = sourceWhatsOn.ShowNames;
        }

        if (target is ProjectionStatusWidget targetProjectionStatus && source is ProjectionStatusWidget sourceProjectionStatus)
        {
            targetProjectionStatus.ClientId = sourceProjectionStatus.ClientId;
            targetProjectionStatus.DisplayIndex = sourceProjectionStatus.DisplayIndex;
            targetProjectionStatus.ShowControls = sourceProjectionStatus.ShowControls;
        }

        if (target is LiveCaptureWidget targetLiveCapture && source is LiveCaptureWidget sourceLiveCapture)
        {
            targetLiveCapture.ClientId = sourceLiveCapture.ClientId;
            targetLiveCapture.DeviceName = sourceLiveCapture.DeviceName;
            targetLiveCapture.EnableAudio = sourceLiveCapture.EnableAudio;
            targetLiveCapture.FillTile = sourceLiveCapture.FillTile;
        }
    }

    private static AudioClipSoundboardWidget CopySoundboard(AudioClipSoundboardWidget source, AudioClipSoundboardWidget target)
    {
        target.ClientId = source.ClientId;
        target.PlayOnScreenKiosk = source.PlayOnScreenKiosk;
        target.SetClipIds(source.GetClipIds());
        target.Columns = Math.Clamp(source.Columns, AudioClipSoundboardWidget.MinColumns, AudioClipSoundboardWidget.MaxColumns);
        return target;
    }

    private static LightingScenesWidget CopyLightingScenes(LightingScenesWidget source, LightingScenesWidget target)
    {
        target.ClientId = source.ClientId;
        target.SetSceneIds(source.GetSceneIds());
        target.Columns = Math.Clamp(source.Columns, LightingScenesWidget.MinColumns, LightingScenesWidget.MaxColumns);
        target.MomentarySeconds = Math.Clamp(source.MomentarySeconds, LightingScenesWidget.MinMomentarySeconds, LightingScenesWidget.MaxMomentarySeconds);
        return target;
    }

    private static int ClampUpNextItems(int maxItems) =>
        Math.Clamp(maxItems, MusicUpNextWidget.MinItems, MusicUpNextWidget.MaxItemsLimit);
}
