using Lanyard.App.Components.AudioClips;
using Lanyard.App.Components.Conditions;
using Lanyard.Application.Services;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.Speech;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Dmx;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App.Components.Automation;

// What the two rule editors share: the lists their dropdowns offer, loading a rule's actions, and
// what happens when an action's type or kiosk changes. The rule page (new look) and the classic
// rule window only add their own layout and when to check and save.
public abstract class AutomationRuleEditorBase : ComponentBase
{
    [Inject] private IClientService ClientService { get; set; } = default!;
    [Inject] private IPlaylistService PlaylistService { get; set; } = default!;
    [Inject] private IProjectionProgramService ProjectionProgramService { get; set; } = default!;
    [Inject] private IDmxSceneService DmxSceneService { get; set; } = default!;
    [Inject] private IAudioClipService AudioClipService { get; set; } = default!;
    [Inject] private IVoicePresetService VoicePresetService { get; set; } = default!;
    [Inject] private ITenantContext Tenant { get; set; } = default!;
    [Inject] private ICompanyFeatureService CompanyFeatures { get; set; } = default!;
    [Inject] private IPartyBookingService PartyBookingService { get; set; } = default!;
    [Inject] private ICompanyLocationService LocationService { get; set; } = default!;
    [Inject] private ICurrentLocationContext LocationContext { get; set; } = default!;
    [Inject] private INotificationService Notifications { get; set; } = default!;
    [Inject] private IDialogService Dialogs { get; set; } = default!;
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = default!;

    protected AutomationRuleForm Form { get; set; } = new();

    protected AutomationRuleOptions Options { get; } = new();

    private LocationScope? _clipScope;

    // The lists every rule needs, whichever rule it is. False, having said why, when one couldn't be
    // loaded.
    protected async Task<bool> LoadOptionsAsync()
    {
        bool loaded = true;

        T ValueOf<T>(Result<T> result, T empty, string what)
        {
            if (result.IsSuccess && result.Data is not null)
            {
                return result.Data;
            }

            loaded = false;
            Notifications.ShowError($"Couldn't load the {what}.");
            LoggerFactory.CreateLogger(GetType()).LogError("Failed to load the {What} for a rule: {Error}", what, result.Error);
            return empty;
        }

        Options.Clients = [.. ValueOf(await ClientService.GetClientsAsync(), [], "kiosks")];

        // The signed-in company's locations only: a platform admin would otherwise see every
        // company's, and a rule can only use its own company's (AutomationRuleService checks).
        Options.Locations = ValueOf(await LocationService.GetLocationsAsync(Tenant.CompanyId), [], "locations");

        // The company's own switch, not the signed-in user's: automation is Admin-only and Admins
        // see every feature, but the play would still be refused for a company without clips.
        // Likewise whether the company has Parties, not whether this user sees the page.
        if (Tenant.CompanyId is int companyId)
        {
            Options.AudioClipsEnabled = await CompanyFeatures.IsEnabledForCompanyAsync(companyId, CompanyFeature.AudioClips);
            Options.PartiesEnabled = await CompanyFeatures.IsEnabledForCompanyAsync(companyId, CompanyFeature.Parties);
        }

        Result<LocationScope> scope = await LocationContext.GetScopeAsync();

        if (scope.IsSuccess && scope.Data is not null)
        {
            _clipScope = scope.Data;
            // Even with audio clips off: a rule that already plays one still names it.
            Options.AudioClips = ValueOf(await AudioClipService.ListAsync(_clipScope), [], "audio clips");
            // A Manager adds clips at their own location, so they need one.
            Options.CanAddClips = Options.AudioClipsEnabled && (_clipScope.IsAdmin || (_clipScope.IsManager && _clipScope.LocationId is not null));
        }

        Options.Playlists = [.. ValueOf(await PlaylistService.GetActivePlaylistSummariesAsync(), [], "playlists")];
        Options.Programs = [.. ValueOf(await ProjectionProgramService.GetProjectionProgramsAsync(), [], "shows")];

        return loaded;
    }

    // The saved rule's actions, each with the screens or scenes its kiosk has.
    protected async Task<List<AutomationActionRow>> LoadActionsAsync(AutomationRule saved)
    {
        List<AutomationActionRow> rows = [.. saved.Actions.Where(a => a.IsActive).OrderBy(a => a.SortOrder).Select(AutomationActionRow.From)];

        foreach (AutomationActionRow row in rows)
        {
            await LoadChoicesAsync(row);
        }

        return rows;
    }

    // A new rule starts on the first kiosk, with one action to fill in.
    protected void StartNewRule(AutomationRuleForm form)
    {
        string firstKiosk = Options.Clients.FirstOrDefault()?.Id.ToString() ?? string.Empty;

        form.TriggerClientIdString = firstKiosk;
        form.Actions.Add(new AutomationActionRow { TargetClientIdString = firstKiosk });
    }

    protected async Task ChangePartyLocationAsync(string? locationId)
    {
        Form.PartyLocationIdString = locationId ?? string.Empty;
        await LoadRoomSuggestionsAsync();
    }

    protected async Task LoadRoomSuggestionsAsync()
    {
        Options.RoomSuggestions = [];

        if (Form.PartyLocationId is not int locationId || !Options.PartiesEnabled)
        {
            return;
        }

        Result<LocationScope> scope = await LocationContext.GetScopeAsync();

        if (scope.IsSuccess && scope.Data is not null)
        {
            Result<List<string>> rooms = await PartyBookingService.GetRoomSuggestionsAsync(scope.Data, locationId);
            Options.RoomSuggestions = rooms.Data ?? [];
        }
    }

    protected async Task ChangeActionTypeAsync(AutomationActionRow row, string? type)
    {
        row.ActionType = type ?? AutomationActionTypes.MusicControl;

        if ((row.UsesScreens && row.Screens.Count == 0) || (row.UsesScenes && row.Scenes.Count == 0))
        {
            await LoadChoicesAsync(row);
        }
    }

    protected async Task ChangeActionKioskAsync(AutomationActionRow row, string? clientId)
    {
        row.TargetClientIdString = clientId ?? string.Empty;

        // Screens and scenes belong to a kiosk, so neither choice survives a change of kiosk.
        row.DisplayIndexString = "default";
        row.Screens = [];
        row.SceneIdString = string.Empty;
        row.Scenes = [];

        await LoadChoicesAsync(row);
    }

    // The screens or scenes the action's kiosk has, for the types that pick one.
    private async Task LoadChoicesAsync(AutomationActionRow row)
    {
        if (!Guid.TryParse(row.TargetClientIdString, out Guid clientId))
        {
            return;
        }

        if (row.UsesScreens)
        {
            Result<IEnumerable<ClientAvailableScreen>> screens = await ClientService.GetClientAvailableScreensAsync(clientId);

            if (screens.IsSuccess && screens.Data is not null)
            {
                row.Screens = [.. screens.Data.Where(x => x.IsActive).OrderBy(x => x.Index)];
            }
            else
            {
                row.Screens = [];
                Notifications.ShowError($"Couldn't load the screens: {screens.Error}");
            }
        }
        else if (row.UsesScenes)
        {
            Result<IEnumerable<DmxSceneDTO>> scenes = await DmxSceneService.GetScenesForClientAsync(clientId);

            if (scenes.IsSuccess && scenes.Data is not null)
            {
                row.Scenes = [.. scenes.Data.OrderBy(x => x.Name)];
            }
            else
            {
                row.Scenes = [];
                Notifications.ShowError($"Couldn't load the DMX scenes: {scenes.Error}");
            }
        }
    }

    // Types an announcement without leaving the rule, then picks it for this action. Uses the
    // Audio clips dialog, so it has the same voices, presets, live parts and checks.
    protected async Task NewAnnouncementAsync(AutomationActionRow row)
    {
        if (_clipScope is null)
        {
            return;
        }

        List<Location> locations = [];

        if (_clipScope.IsAdmin && _clipScope.CompanyId is int companyId)
        {
            Result<List<Location>> all = await LocationService.GetLocationsAsync(companyId);
            locations = all.IsSuccess ? [.. (all.Data ?? []).Where(x => x.IsActive).OrderBy(x => x.Name)] : [];
        }
        else if (_clipScope.LocationId is int own)
        {
            locations = [new Location { Id = own, CompanyId = _clipScope.CompanyId ?? 0, Name = _clipScope.LocationDisplayName ?? "Your location" }];
        }

        Result<List<VoicePresetSummary>> presets = await VoicePresetService.ListAsync(_clipScope);
        HashSet<Guid> before = [.. Options.AudioClips.Select(c => c.Id)];

        DialogResult result = await Dialogs.ShowDialogAsync<AddEditAudioClipDialog>(options =>
        {
            options.Width = "520px";
            options.Modal = true;
            options.Parameters.Add(nameof(AddEditAudioClipDialog.Scope), _clipScope);
            options.Parameters.Add(nameof(AddEditAudioClipDialog.Locations), locations);
            options.Parameters.Add(nameof(AddEditAudioClipDialog.CanChooseEveryLocation), _clipScope.IsAdmin);
            options.Parameters.Add(nameof(AddEditAudioClipDialog.StartWithSpeech), true);
            options.Parameters.Add(nameof(AddEditAudioClipDialog.Presets), (presets.Data ?? []).Select(x => x.Preset).ToList());
        });

        if (result.Value is not true)
        {
            return;
        }

        Result<List<AudioClip>> clips = await AudioClipService.ListAsync(_clipScope);
        Options.AudioClips = clips.Data ?? [];

        if (Options.AudioClips.Where(c => !before.Contains(c.Id)).OrderByDescending(c => c.CreateDate).FirstOrDefault() is AudioClip added)
        {
            row.AudioClipIdString = added.Id.ToString();
        }
    }
}

// What the rule editors' dropdowns offer.
public sealed class AutomationRuleOptions
{
    public IReadOnlyList<ClientConnectedDTO> Clients { get; set; } = [];
    public IReadOnlyList<Location> Locations { get; set; } = [];
    public IReadOnlyList<Playlist> Playlists { get; set; } = [];
    public IReadOnlyList<ProjectionProgram> Programs { get; set; } = [];
    public IReadOnlyList<AudioClip> AudioClips { get; set; } = [];
    public IReadOnlyList<string> RoomSuggestions { get; set; } = [];

    // Off when the company doesn't have audio clips or parties. A rule that already uses one keeps
    // the option, so it still shows what it does.
    public bool AudioClipsEnabled { get; set; }
    public bool PartiesEnabled { get; set; }
    public bool CanAddClips { get; set; }

    public ClientConnectedDTO? Client(string clientId) =>
        Guid.TryParse(clientId, out Guid id) ? Clients.FirstOrDefault(c => c.Id == id) : null;

    public string? ClientName(Guid clientId) => Clients.FirstOrDefault(c => c.Id == clientId)?.Name;

    public string? LocationName(int locationId) => Locations.FirstOrDefault(l => l.Id == locationId)?.Name;
}
