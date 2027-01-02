using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Checklists;
using Lanyard.Application.Services.Dmx;
using Lanyard.Application.Services.Features;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record DashboardSummaryInfo(Guid Id, string Name, string? Description, int Widgets, string? LastChanged, List<string> ShownByShows);

public record DashboardList(List<DashboardSummaryInfo> Dashboards, Guid? EveryonesHomeScreen, Guid? YourHomeScreen);

public record WidgetInfo(
    Guid Id, string Type, string? Title, bool ShowTitle, int X, int Y, int Width, int Height, bool HideOnPhone, int? PhoneOrder,
    string OnSignInKiosks, bool UsableBeforeSignIn,
    Dictionary<string, JsonElement> Settings, List<AutomationConditionInfo> OnlyShowWhen);

public record DashboardInfo(Guid Id, string Name, string? Description, bool FitToScreen, int RowHeight, string? LastChanged, List<WidgetInfo> Widgets);

public record WidgetSettingInfo(string Name, string Takes, JsonElement StartsAs);

public record WidgetTypeInfo(string Type, int Width, int Height, List<WidgetSettingInfo> Settings);

public record WidgetTypeList(List<WidgetTypeInfo> Types);

public record HomeScreenInfo(string Showing, Guid? DashboardId);

public record DashboardDone(string Message);

// The dashboards list and a dashboard's view page, which are open to everyone in the company.
[McpServerToolType]
[Authorize]
public class DashboardTools(IDashboardService dashboards, IDmxSceneButtonService sceneButtons, IAutomationButtonService ruleButtons, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_dashboards_press_scene", Title = "Press a lighting scene on a dashboard", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Starts or stops a scene on a LightingScenes widget, or on a Button whose actionType is RunLightingScene, or stops every scene on its kiosk, on the lights in the venue. Starting one stops any it shares a light with; a momentary one runs over the top for the widget's momentarySeconds.")]
    public async Task<DashboardDone> PressSceneAsync(
        Guid widgetId,
        [Description("One of the widget's sceneIds, or the button's dmxSceneId. Leave out to stop every scene, which a Button can't do.")] Guid? sceneId = null,
        [Description("False stops it.")] bool on = true)
    {
        WidgetPress press = new(widgetId, IsTap: false);

        if (sceneId is not Guid scene)
        {
            AgentCaller.Unwrap(await sceneButtons.StopAllAsync(press));
            return new DashboardDone("Stopped every scene. The lights stay as they are.");
        }

        AgentCaller.Unwrap(await sceneButtons.PressAsync(press, scene, on));
        return new DashboardDone(on ? "Started the scene." : "Stopped the scene.");
    }

    [McpServerTool(Name = "lanyard_dashboards_run_rule_button", Title = "Press an automation rule button on a dashboard", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Runs the automation rule of a Button whose actionType is RunAutomationRule, in the venue, now. The rule's only-if conditions still apply, and it's in the automation log as pressed by you.")]
    public async Task<DashboardDone> RunRuleButtonAsync(Guid widgetId)
    {
        AutomationButtonRunResult run = AgentCaller.Unwrap(await ruleButtons.PressAsync(new WidgetPress(widgetId, IsTap: false)));

        return new DashboardDone(run.Outcome switch
        {
            AutomationButtonOutcome.Skipped => $"The rule didn't run: {run.SkipReason}",
            AutomationButtonOutcome.Failed => "The rule ran, but at least one of its actions didn't work. The automation log says which.",
            _ => "The rule ran."
        });
    }

    [McpServerTool(Name = "lanyard_dashboards_list", Title = "List dashboards", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The company's dashboards, which shows put them on a kiosk screen, and which one is everyone's or your home screen.")]
    public async Task<DashboardList> ListAsync()
    {
        Result<Guid?> everyones = await dashboards.GetOrganisationDefaultDashboardIdAsync();
        Result<Guid?> yours = await dashboards.GetDefaultDashboardIdAsync(await caller.GetUserIdAsync());

        if (!everyones.IsSuccess || !yours.IsSuccess)
        {
            throw new McpException(everyones.Error ?? yours.Error ?? "Couldn't read the home screens.");
        }

        return new DashboardList([.. AgentCaller.Unwrap(await dashboards.GetDashboardCardsAsync()).Select(x => new DashboardSummaryInfo(
            x.Id, x.Name, x.Description, x.Widgets.Count, AgentText.DateAndTime(x.LastUpdateDate), [.. x.ProjectionPrograms]))],
            everyones.Data, yours.Data);
    }

    [McpServerTool(Name = "lanyard_dashboards_get", Title = "Get a dashboard", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How one dashboard is laid out: every widget, where it is on the 12-column grid and its settings. It doesn't give what a widget is showing; use that area's own tools for the figures.")]
    public async Task<DashboardInfo> GetAsync(Guid dashboardId) => Describe(AgentCaller.Unwrap(await dashboards.GetDashboardAsync(dashboardId)));

    [McpServerTool(Name = "lanyard_home_screen_get", Title = "Your home screen", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What you see on your home page: a dashboard, or the standard page.")]
    public async Task<HomeScreenInfo> GetHomeScreenAsync()
    {
        HomeScreenDashboardSelection selection = AgentCaller.Unwrap(await dashboards.GetHomeScreenDashboardAsync(await caller.GetUserIdAsync()));

        return selection.DashboardId is Guid id
            ? new HomeScreenInfo((await dashboards.GetDashboardAsync(id)).Data?.Name ?? "A dashboard", id)
            : new HomeScreenInfo("The standard home page", null);
    }

    [McpServerTool(Name = "lanyard_home_screen_set", Title = "Choose your home screen", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes your own home page. Pass a dashboard, or say standard to always have the standard page, or default to go back to whatever everyone else has.")]
    public async Task<HomeScreenInfo> SetHomeScreenAsync([Description("A dashboard's id, standard, or default.")] string show)
    {
        string userId = await caller.GetUserIdAsync();
        string choice = show.Trim().ToLowerInvariant();

        if (Guid.TryParse(choice, out Guid dashboardId))
        {
            AgentCaller.Unwrap(await dashboards.SetDefaultDashboardIdAsync(userId, dashboardId));
        }
        else if (choice is "standard" or "default")
        {
            AgentCaller.Unwrap(await dashboards.SetDefaultDashboardIdAsync(userId, null));
            AgentCaller.Unwrap(await dashboards.SetUseStandardHomePageAsync(userId, choice == "standard"));
        }
        else
        {
            throw new McpException("show must be a dashboard's id, standard, or default.");
        }

        return await GetHomeScreenAsync();
    }

    internal static DashboardInfo Describe(Dashboard x) => new(x.Id, x.Name, x.Description, x.FitToScreen, x.RowHeight, AgentText.DateAndTime(x.LastUpdateDate),
        [.. x.Widgets.OrderBy(w => w.GridY).ThenBy(w => w.GridX).Select(w => new WidgetInfo(
            w.Id, w.Type.ToString(), w.Title, w.ShowTitle, w.GridX, w.GridY, w.GridW, w.GridH, w.HideOnPhone, w.PhoneOrder,
            w.KioskAudience.ToString(), w.UsableSignedOut,
            AgentWidgetSettings.Read(w), [.. ConditionRows.From(WidgetShowConditions.Parse(w.ShowConditionsJson)).Select(AutomationTools.Describe)]))]);
}

// The dashboard designer, and the parts of the list only Admins and Managers see.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class DashboardDesignerTools(
    IDashboardService dashboards, IChecklistService checklists, IAutomationRuleService rules, IDmxSceneService scenes, AgentCaller caller, AgentLookups lookups)
{
    private const int MaxNameLength = 100;
    private const int MaxDescriptionLength = 500;

    [McpServerTool(Name = "lanyard_dashboards_widget_types", Title = "Widgets a dashboard can have", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every kind of widget you can add, the size it starts at, and its settings with what each takes and starts as.")]
    public async Task<WidgetTypeList> ListTypesAsync()
    {
        List<WidgetTypeInfo> types = [];

        foreach (WidgetType type in AgentWidgetSettings.All)
        {
            if (!await IsOfferedAsync(type))
            {
                continue;
            }

            DashboardWidget widget = AgentWidgetSettings.Create(type);
            Dictionary<string, JsonElement> starts = AgentWidgetSettings.Read(widget);

            types.Add(new WidgetTypeInfo(type.ToString(), widget.GridW, widget.GridH,
                [.. AgentWidgetSettings.SettingsOf(widget.GetType()).Select(x => new WidgetSettingInfo(
                    AgentWidgetSettings.NameOf(x), Takes(x), starts[AgentWidgetSettings.NameOf(x)]))]));
        }

        return new WidgetTypeList(types);
    }

    [McpServerTool(Name = "lanyard_dashboards_create", Title = "Make a dashboard", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes an empty dashboard, or a copy of another. Add widgets to it with lanyard_dashboards_save_widget. To put it on a kiosk screen, add it to a show.")]
    public async Task<DashboardInfo> CreateAsync(
        [Description("Leave out when copying, to have it named after the original.")] string? name = null,
        string? description = null,
        [Description("Copies this dashboard and its widgets.")] Guid? copyOf = null)
    {
        CheckLengths(name, description);

        if (copyOf is not Guid original)
        {
            return await GetAsync(AgentCaller.Unwrap(await dashboards.CreateDashboardAsync(new Dashboard { Name = name ?? string.Empty, Description = description })));
        }

        Guid copy = AgentCaller.Unwrap(await dashboards.DuplicateDashboardAsync(original));

        return name is null && description is null ? await GetAsync(copy) : await UpdateAsync(copy, name, description);
    }

    [McpServerTool(Name = "lanyard_dashboards_update", Title = "Change a dashboard", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a dashboard's name, description or layout options. Only what you pass is changed. Screens showing it update.")]
    public async Task<DashboardInfo> UpdateAsync(
        Guid dashboardId,
        string? name = null,
        [Description("An empty string clears it.")] string? description = null,
        [Description("Stretch the layout to fill the screen, for a TV.")] bool? fitToScreen = null,
        [Description("Height of one grid row in pixels, 60 to 240.")] int? rowHeight = null,
        [Description("Close the gaps between widgets.")] bool tidyUp = false)
    {
        CheckLengths(name, description);

        Dashboard dashboard = await LoadAsync(dashboardId);
        dashboard.Name = name ?? dashboard.Name;
        dashboard.Description = AgentText.Change(description, dashboard.Description);
        dashboard.FitToScreen = fitToScreen ?? dashboard.FitToScreen;
        dashboard.RowHeight = rowHeight ?? dashboard.RowHeight;

        if (tidyUp)
        {
            Arrange(dashboard, DashboardLayoutEngine.Compact(Layout(dashboard)));
        }

        return await SaveAsync(dashboard);
    }

    [McpServerTool(Name = "lanyard_dashboards_save_widget", Title = "Add or change a widget", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a widget to a dashboard, or changes one if you pass its id. Only what you pass is changed. The grid is 12 columns wide, and widgets in the way are pushed down. "
        + "Call lanyard_dashboards_widget_types for the types and their settings.")]
    public async Task<DashboardInfo> SaveWidgetAsync(
        Guid dashboardId,
        [Description("Leave out to add a widget.")] Guid? widgetId = null,
        [Description("Needed when adding. A widget's type can't be changed afterwards.")] string? type = null,
        [Description("An empty string clears it.")] string? title = null,
        [Description("Show the title above the widget.")] bool? showTitle = null,
        [Description("Column of its left edge, from 0. Leave x and y out when adding to use the first free space.")] int? x = null,
        [Description("Row of its top edge, from 0.")] int? y = null,
        [Description("Columns, 1 to 12.")] int? width = null,
        [Description("Rows.")] int? height = null,
        [Description("Leave it out on phones.")] bool? hideOnPhone = null,
        [Description("Its place in the phone layout, from 0.")] int? phoneOrder = null,
        [Description("When it shows on a kiosk screen set to show chosen widgets before staff sign in: SignedIn (what new widgets start as), Always or SignedOut. Other screens ignore it.")] string? onSignInKiosks = null,
        [Description("Let anyone use it there before sign-in. Otherwise it is only to look at, and pressing it asks for sign-in.")] bool? usableBeforeSignIn = null,
        [Description("The widget's own settings, by name. Only the ones you pass change, except that a new locationId turns showNames and showAllergies off unless you pass them too.")] Dictionary<string, JsonElement>? settings = null,
        [Description("Only show the widget while all of these are true. An empty list removes them.")] AutomationConditionInfo[]? onlyShowWhen = null)
    {
        Dashboard dashboard = await LoadAsync(dashboardId);
        DashboardWidget widget;

        if (widgetId is Guid id)
        {
            widget = dashboard.Widgets.FirstOrDefault(w => w.Id == id) ?? throw new McpException("That widget isn't on this dashboard.");

            if (type is not null && AgentCaller.ParseEnum<WidgetType>(type, "type") != widget.Type)
            {
                throw new McpException("A widget's type can't be changed. Remove it and add the one you want.");
            }
        }
        else
        {
            WidgetType wanted = AgentCaller.ParseEnum<WidgetType>(type ?? throw new McpException("Say which type of widget to add."), "type");

            if (!await IsOfferedAsync(wanted))
            {
                throw new McpException($"{wanted} widgets aren't available: that feature is switched off.");
            }

            widget = AgentWidgetSettings.Create(wanted);
        }

        bool kioskOwnsText = widgetId is not null && widget is TextAreaWidget { EditableOnKiosk: true };
        string? textBefore = (widget as TextAreaWidget)?.Content;

        if (settings is not null)
        {
            List<PropertyInfo> changed = AgentWidgetSettings.Apply(widget, settings);
            await CheckIdsAsync(widget, changed);

            if (widgetId is not null && changed.Any(IsLocation))
            {
                AgentWidgetSettings.StartScreenChoicesAgain(widget, settings);
            }
        }

        if (kioskOwnsText && widget is TextAreaWidget { EditableOnKiosk: true } text && text.Content != textBefore)
        {
            throw new McpException("This text is edited on the kiosk showing it. Set editableOnKiosk to false to change it here.");
        }

        if (onlyShowWhen is not null)
        {
            widget.ShowConditionsJson = await ReadConditionsAsync(onlyShowWhen);
        }

        widget.Title = AgentText.Change(title, widget.Title);
        widget.ShowTitle = showTitle ?? widget.ShowTitle;
        widget.HideOnPhone = hideOnPhone ?? widget.HideOnPhone;
        widget.PhoneOrder = phoneOrder ?? widget.PhoneOrder;
        widget.KioskAudience = onSignInKiosks is null ? widget.KioskAudience : AgentCaller.ParseEnum<KioskWidgetAudience>(onSignInKiosks, "onSignInKiosks");
        widget.UsableSignedOut = usableBeforeSignIn ?? widget.UsableSignedOut;

        List<WidgetRect> layout = Layout(dashboard);

        if (widgetId is null)
        {
            layout = DashboardLayoutEngine.Place(layout, new WidgetRect(widget.Id, x ?? 0, y ?? 0, width ?? widget.GridW, height ?? widget.GridH), x is not null || y is not null);
            dashboard.Widgets.Add(widget);
        }
        else
        {
            if (x is not null || y is not null)
            {
                layout = DashboardLayoutEngine.Move(layout, widget.Id, x ?? widget.GridX, y ?? widget.GridY);
            }

            if (width is not null || height is not null)
            {
                layout = DashboardLayoutEngine.Resize(layout, widget.Id, width ?? widget.GridW, height ?? widget.GridH);
            }
        }

        Arrange(dashboard, layout);

        return await SaveAsync(dashboard);
    }

    [McpServerTool(Name = "lanyard_dashboards_remove_widget", Title = "Remove a widget", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes a widget off a dashboard. Its settings go with it.")]
    public async Task<DashboardInfo> RemoveWidgetAsync(Guid dashboardId, Guid widgetId)
    {
        Dashboard dashboard = await LoadAsync(dashboardId);

        if (dashboard.Widgets.RemoveAll(x => x.Id == widgetId) == 0)
        {
            throw new McpException("That widget isn't on this dashboard.");
        }

        return await SaveAsync(dashboard);
    }

    [McpServerTool(Name = "lanyard_dashboards_delete", Title = "Delete a dashboard", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a dashboard. This can't be undone. Shows that put it on a kiosk will have nothing to show there, and anyone with it as their home screen goes back to the default.")]
    public async Task<DashboardDone> DeleteAsync(Guid dashboardId)
    {
        Dashboard dashboard = await LoadAsync(dashboardId);
        AgentCaller.Unwrap(await dashboards.DeleteDashboardAsync(dashboardId));

        return new DashboardDone($"Deleted {dashboard.Name}.");
    }

    [McpServerTool(Name = "lanyard_dashboards_set_everyones_home_screen", Title = "Choose everyone's home screen", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets the home screen for everyone in the company who hasn't chosen their own.")]
    public async Task<DashboardDone> SetEveryonesHomeScreenAsync([Description("Leave out to go back to the standard home page.")] Guid? dashboardId = null)
    {
        AgentCaller.Unwrap(await dashboards.SetOrganisationDefaultDashboardIdAsync(dashboardId));

        return new DashboardDone(dashboardId is null ? "Everyone's home screen is the standard page." : "Everyone's home screen is changed.");
    }

    private async Task<DashboardInfo> GetAsync(Guid id) => DashboardTools.Describe(await LoadAsync(id));

    // Tidies overlaps left by old layouts, as the designer does when it opens one.
    private async Task<Dashboard> LoadAsync(Guid id)
    {
        Dashboard dashboard = AgentCaller.Unwrap(await dashboards.GetDashboardAsync(id));
        Arrange(dashboard, DashboardLayoutEngine.Normalize(Layout(dashboard)));

        return dashboard;
    }

    // Refused, rather than overwritten, if someone saved the dashboard in between.
    private async Task<DashboardInfo> SaveAsync(Dashboard dashboard)
    {
        AgentCaller.Unwrap(await dashboards.SaveDashboardAsync(dashboard));

        return await GetAsync(dashboard.Id);
    }

    private static List<WidgetRect> Layout(Dashboard dashboard) => [.. dashboard.Widgets.Select(x => new WidgetRect(x.Id, x.GridX, x.GridY, x.GridW, x.GridH))];

    private static void Arrange(Dashboard dashboard, List<WidgetRect> layout)
    {
        Dictionary<Guid, WidgetRect> places = layout.ToDictionary(x => x.Id);

        foreach (DashboardWidget widget in dashboard.Widgets)
        {
            WidgetRect place = places[widget.Id];
            (widget.GridX, widget.GridY, widget.GridW, widget.GridH) = (place.X, place.Y, place.W, place.H);
        }
    }

    private async Task<bool> IsOfferedAsync(WidgetType type) =>
        CompanyFeatureCatalog.ForWidget(type) is not CompanyFeature feature || await lookups.IsFeatureOnAsync(feature);

    private static void CheckLengths(string? name, string? description)
    {
        if (name is not null && (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaxNameLength))
        {
            throw new McpException($"The name must be 1 to {MaxNameLength} characters.");
        }

        if (description?.Trim().Length > MaxDescriptionLength)
        {
            throw new McpException($"The description can be up to {MaxDescriptionLength} characters.");
        }
    }

    // What the settings panel's picker for each id would have offered. An id setting that isn't
    // listed here is refused, so a new one can't go in unchecked.
    private async Task CheckIdsAsync(DashboardWidget widget, List<PropertyInfo> changed)
    {
        foreach (PropertyInfo setting in changed)
        {
            string name = AgentWidgetSettings.NameOf(setting);

            if (widget is AudioClipSoundboardWidget board && setting.Name == nameof(AudioClipSoundboardWidget.ClipIds))
            {
                await CheckClipsAsync(board);
            }
            else if (widget is LightingScenesWidget && setting.Name == nameof(LightingScenesWidget.ClientId) && !changed.Exists(x => x.Name == nameof(LightingScenesWidget.SceneIds)))
            {
                throw new McpException("Scenes belong to one kiosk. Pass sceneIds for the new one too.");
            }
            else if (widget is LightingScenesWidget lights && setting.Name == nameof(LightingScenesWidget.SceneIds))
            {
                await CheckScenesAsync(lights);
            }
            else if (setting.Name == nameof(ButtonWidget.DmxSceneId))
            {
                continue;
            }
            else if (setting.GetValue(widget) is int location && IsLocation(setting))
            {
                await caller.ResolveLocationAsync(location);
            }
            else if (setting.GetValue(widget) is Guid id && !(await IdsForAsync(setting.Name)).Contains(id))
            {
                throw new McpException($"{name} isn't an id you can use here.");
            }
        }

        // Scenes belong to one kiosk, so either changing can leave the two not matching. A button that does
        // something else now can keep its old scene, which is checked again if it goes back to running it.
        if (widget is ButtonWidget { DmxSceneId: Guid scene } button
            && (changed.Exists(x => x.Name == nameof(ButtonWidget.DmxSceneId))
                || (button.ActionType == ButtonActionType.RunLightingScene && changed.Exists(x => x.Name is nameof(ButtonWidget.ClientId) or nameof(ButtonWidget.ActionType))))
            && !(await SceneIdsOnAsync(button.ClientId)).Contains(scene))
        {
            throw new McpException("dmxSceneId must be the id of a scene on the button's kiosk, its clientId.");
        }
    }

    private async Task CheckClipsAsync(AudioClipSoundboardWidget board)
    {
        if (!AreIds(board.ClipIds, board.GetClipIds(), await lookups.GetAudioClipIdsAsync()))
        {
            throw new McpException("clipIds must be the ids of audio clips you can use, separated by commas, each once.");
        }
    }

    private async Task CheckScenesAsync(LightingScenesWidget widget)
    {
        if (!AreIds(widget.SceneIds, widget.GetSceneIds(), await SceneIdsOnAsync(widget.ClientId)))
        {
            throw new McpException("sceneIds must be the ids of scenes on the widget's kiosk, separated by commas, each once.");
        }
    }

    private async Task<HashSet<Guid>> SceneIdsOnAsync(Guid? kioskId) =>
        kioskId is Guid kiosk ? [.. AgentCaller.Unwrap(await scenes.GetScenesForClientAsync(kiosk)).Select(x => x.Id)] : [];

    private static bool AreIds(string? given, List<Guid> read, HashSet<Guid> allowed) =>
        read.Count == (given ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length && read.All(allowed.Contains);

    public static bool IsLocation(PropertyInfo setting) => setting.Name == "LocationId";

    public static bool IsKnownId(string setting) => setting is "ClientId" or "ProjectionProgramId" or "PlaylistId" or "AutomationRuleId" or "DmxSceneId" or "ChecklistCardChecklistId";

    private async Task<HashSet<Guid>> IdsForAsync(string setting) => setting switch
    {
        "ClientId" => await lookups.GetKioskIdsAsync(),
        "ProjectionProgramId" => await lookups.GetShowIdsAsync(),
        "PlaylistId" => await lookups.GetPlaylistIdsAsync(),
        "AutomationRuleId" => [.. AgentCaller.Unwrap(await rules.GetRulesAsync()).Select(x => x.Id)],
        "ChecklistCardChecklistId" => [.. AgentCaller.Unwrap(await checklists.GetPickableChecklistsAsync(await caller.GetScopeAsync())).Select(x => x.Id)],
        _ => []
    };

    private static string Takes(PropertyInfo setting) => setting.Name switch
    {
        "ClientId" => "a kiosk's id",
        "ProjectionProgramId" => "a show's id",
        "PlaylistId" => "a playlist's id",
        "AutomationRuleId" => "an automation rule's id",
        "DmxSceneId" => "a lighting scene's id, on the kiosk in clientId",
        "ChecklistCardChecklistId" => "a checklist's id",
        "ClipIds" => "audio clip ids, separated by commas",
        "SceneIds" => "ids of lighting scenes on the kiosk, separated by commas",
        "MomentarySeconds" => "a whole number, 1 to 60",
        "LocationId" => "a location's id",
        "Content" => "HTML",
        "ShowNames" => "true or false. True puts children's first names (and, on Party day, ages) on kiosk screens, so only for a screen customers can't see, and only when the person asks",
        "ShowAllergies" => "true or false. True marks parties that have allergies on kiosk screens, never what they are, so only for a screen customers can't see, and only when the person asks",
        _ => AgentWidgetSettings.Describe(setting.PropertyType)
    };

    private async Task<string?> ReadConditionsAsync(AutomationConditionInfo[] conditions)
    {
        HashSet<Guid> kiosks = conditions.Any(x => x.KioskId is not null) ? await lookups.GetKioskIdsAsync() : [];

        foreach (AutomationConditionInfo condition in conditions)
        {
            if (condition.KioskId is Guid kiosk && !kiosks.Contains(kiosk))
            {
                throw new McpException("There is no such kiosk.");
            }

            if (condition.LocationId is int location)
            {
                await caller.ResolveLocationAsync(location);
            }
        }

        List<AutomationRuleCondition> read = ConditionRows.ToConditions([.. conditions.Select(AutomationTools.ReadCondition)]);

        return AutomationRuleService.ValidateConditions(read) is string error ? throw new McpException(error) : WidgetShowConditions.Serialize(read);
    }
}
