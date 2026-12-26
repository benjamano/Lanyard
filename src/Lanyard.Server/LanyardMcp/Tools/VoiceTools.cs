using System.ComponentModel;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Audio;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record VoiceInfo(string VoiceId, string Name, string Description);

public record VoicePresetInfo(
    Guid VoicePresetId, string Name, int? LocationId, string? Location, string VoiceId, double Speed, int Pitch, string? Effect, int UsedByAnnouncements, bool YouCanChangeIt);

public record VoiceEffectInfo(string Effect, string Description);

public record VoiceLivePart(string Write, string Says, string Example);

public record VoiceList(List<VoiceInfo> Voices, List<VoicePresetInfo> Presets, List<VoiceEffectInfo> Effects, List<VoiceLivePart> LiveParts);

public record VoicePresetRemoved(Guid VoicePresetId, string Name);

public record VoicePreview(string Link, int OpensForMinutes);

// The Announce page, and the voices half of the Audio clips page.
[McpServerToolType]
[Authorize(Roles = AudioClipRoles.Play)]
[RequiresFeature(CompanyFeature.AudioClips)]
public class VoiceTools(IVoicePresetService presets, IAudioClipService clips, ILiveAnnouncementService announcements, AgentCaller caller)
{
    private const int PreviewMinutes = 10;

    [McpServerTool(Name = "lanyard_voices_list", Title = "Voices for announcements", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The computer voices and saved voice presets that can speak announcements, the effects a preset can have, and the live parts a saved announcement can say.")]
    public async Task<VoiceList> ListAsync()
    {
        LocationScope scope = await caller.GetScopeAsync();

        return new VoiceList(
            [.. clips.ListVoices().Where(x => x.IsInstalled).Select(x => new VoiceInfo(x.Id, x.Name, x.Description))],
            [.. AgentCaller.Unwrap(await presets.ListAsync(scope)).Select(x => Describe(x, scope))],
            [.. SpeechEffectCatalogue.Effects.Select(x => new VoiceEffectInfo(x.Effect.ToString(), x.Description))],
            [.. SpeechTemplate.Parts.Select(x => new VoiceLivePart(SpeechTemplate.Token(x.Key), x.Description, SpeechTemplate.ExampleFor(x.Key)))]);
    }

    [McpServerTool(Name = "lanyard_announce", Title = "Make a live announcement", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Speaks words out loud in the venue, straight away, on the kiosks you choose, over the music. Customers and staff will hear it and it can't be taken back, "
        + "so check the words first. It is kept for 30 days with the person's name. One announcement every 5 seconds. Stop one with lanyard_clips_stop.")]
    public async Task<ClipPlayResult> AnnounceAsync(
        [Description("Up to 300 characters. Live parts such as {party.child-name} only work in saved announcements.")] string words,
        [Description("From lanyard_clips_kiosks: ones with readyForAnnouncements.")] Guid[] kioskIds,
        [Description("A saved voice. Give this or voiceId, or neither for the usual voice.")] Guid? voicePresetId = null,
        string? voiceId = null,
        [Description("0.5 to 2, 1 being normal. Not with a preset.")] double? speed = null,
        [Description("-12 to 12. Not with a preset.")] int? pitch = null)
    {
        LiveAnnouncement announcement = new(words, VoiceChoice.From(clips.ListVoices(), voicePresetId, voiceId, speed, pitch), voicePresetId, kioskIds);

        return AudioClipTools.DescribeOutcomes(AgentCaller.Unwrap(
            await announcements.SpeakNowAsync(await caller.GetScopeAsync(), announcement, await caller.GetUserIdAsync())));
    }

    [McpServerTool(Name = "lanyard_voices_preview", Title = "Hear an announcement first", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Makes a recording of an announcement for the person to check. Nothing plays in the venue. Gives a link on the Lanyard site that only works in a browser "
        + "where they are signed in to Lanyard, for 10 minutes. Live parts are filled with examples.")]
    public async Task<VoicePreview> PreviewAsync(
        string words,
        [Description("A saved voice. Give this or voiceId, or neither for the usual voice.")] Guid? voicePresetId = null,
        string? voiceId = null,
        [Description("0.5 to 2, 1 being normal. Not with a preset.")] double? speed = null,
        [Description("-12 to 12. Not with a preset.")] int? pitch = null,
        [Description("ArenaEcho, HallReverb, Radio or Robot. To try out a preset before saving it, so not with a preset.")] string? effect = null)
    {
        if (voicePresetId is not null && effect is not null)
        {
            throw new McpException("A preset has its own effect. Give voiceId to try another one.");
        }

        SpeechVoiceSettings voice = VoiceChoice.From(clips.ListVoices(), voicePresetId, voiceId, speed, pitch) with { Effects = effect is null ? null : ParseEffect(effect) };
        Guid preview = AgentCaller.Unwrap(await clips.PreviewSpeechAsync(await caller.GetScopeAsync(), new AudioClipSpeech(words, voice, voicePresetId), await caller.GetUserIdAsync()));

        return new VoicePreview($"/api/speech/preview/{preview:N}", PreviewMinutes);
    }

    [McpServerTool(Name = "lanyard_voices_save_preset", Title = "Add or change a voice preset", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Saves a voice with its speed, pitch and effect to use again, or changes one if voicePresetId is given. When changing, only what you pass is changed, "
        + "and every announcement that uses the preset is spoken again with it, which can take a while.")]
    public async Task<VoicePresetInfo> SavePresetAsync(
        [Description("The preset to change. Leave out to add one.")] Guid? voicePresetId = null,
        [Description("Needed when adding.")] string? name = null,
        [Description("From lanyard_voices_list. Needed when adding.")] string? voiceId = null,
        [Description("0.5 to 2, 1 being normal")] double? speed = null,
        [Description("-12 to 12")] int? pitch = null,
        [Description("ArenaEcho, HallReverb, Radio, Robot, or an empty string for none.")] string? effect = null,
        [Description("The only location that can use it. When adding, leave out for your current location.")] int? locationId = null,
        [Description("true for a preset every location can use. Admins only.")] bool everyLocation = false)
    {
        if (everyLocation && locationId is not null)
        {
            throw new McpException("Give locationId or everyLocation, not both.");
        }

        LocationScope scope = await caller.GetScopeAsync();
        VoicePreset? current = voicePresetId is Guid id ? (await LoadAsync(scope, id)).Preset : null;

        if (current is null && (name is null || voiceId is null))
        {
            throw new McpException("To add a preset, give name and voiceId.");
        }

        VoicePresetDetails details = new(
            name ?? current!.Name,
            everyLocation ? null : current is not null && locationId is null ? current.LocationId : await caller.ResolveLocationAsync(locationId),
            voiceId ?? current!.VoiceId,
            speed ?? current?.Rate ?? 1.0,
            pitch ?? current?.Pitch ?? 0,
            effect is null ? SpeechEffectCatalogue.Parse(current?.EffectsJson) : ParseEffect(effect));

        string userId = await caller.GetUserIdAsync();
        VoicePreset saved = AgentCaller.Unwrap(current is null
            ? await presets.CreateAsync(scope, details, userId)
            : await presets.UpdateAsync(scope, current.Id, details, userId));

        return Describe(await LoadAsync(scope, saved.Id), scope);
    }

    [McpServerTool(Name = "lanyard_voices_remove_preset", Title = "Delete a voice preset", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Deletes a voice preset. This can't be undone. Refused while an announcement uses it.")]
    public async Task<VoicePresetRemoved> RemovePresetAsync(Guid voicePresetId)
    {
        LocationScope scope = await caller.GetScopeAsync();
        VoicePresetSummary preset = await LoadAsync(scope, voicePresetId);
        AgentCaller.Unwrap(await presets.DeleteAsync(scope, voicePresetId));

        return new VoicePresetRemoved(voicePresetId, preset.Preset.Name);
    }

    private async Task<VoicePresetSummary> LoadAsync(LocationScope scope, Guid presetId) =>
        AgentCaller.Unwrap(await presets.ListAsync(scope)).FirstOrDefault(x => x.Preset.Id == presetId)
        ?? throw new McpException("There's no such voice preset. Call lanyard_voices_list to see them.");

    private static List<SpeechEffect> ParseEffect(string effect) =>
        string.IsNullOrWhiteSpace(effect) ? [] : [AgentCaller.ParseEnum<SpeechEffect>(effect, nameof(effect))];

    private VoicePresetInfo Describe(VoicePresetSummary summary, LocationScope scope)
    {
        VoicePreset x = summary.Preset;
        IReadOnlyList<SpeechEffect> effects = SpeechEffectCatalogue.Parse(x.EffectsJson);

        return new VoicePresetInfo(
            x.Id, x.Name, x.LocationId, x.Location?.Name, x.VoiceId, x.Rate, x.Pitch, effects.Count == 0 ? null : effects[0].ToString(), summary.UsedBy, presets.CanManage(scope, x.LocationId));
    }
}

// How an agent says which voice to use: a preset, or a voice with its own speed and pitch.
internal static class VoiceChoice
{
    public static SpeechVoiceSettings From(IReadOnlyList<SpeechVoiceOption> voices, Guid? presetId, string? voiceId, double? speed, int? pitch)
    {
        if (presetId is not null)
        {
            // The service swaps in the preset's own voice.
            return voiceId is null && speed is null && pitch is null
                ? new SpeechVoiceSettings(SpeechVoiceCatalogue.DefaultVoiceId)
                : throw new McpException("A preset has its own voice, speed and pitch. Give voicePresetId, or voiceId with speed and pitch.");
        }

        List<SpeechVoiceOption> installed = [.. voices.Where(x => x.IsInstalled)];

        if (installed.Count == 0)
        {
            throw new McpException("No voices are installed on this server.");
        }

        if (voiceId is not null && installed.All(x => x.Id != voiceId))
        {
            throw new McpException("There's no such voice. Call lanyard_voices_list to see them.");
        }

        string voice = voiceId ?? (installed.Any(x => x.Id == SpeechVoiceCatalogue.DefaultVoiceId) ? SpeechVoiceCatalogue.DefaultVoiceId : installed[0].Id);

        return new SpeechVoiceSettings(voice, speed ?? 1.0, pitch ?? 0);
    }
}
