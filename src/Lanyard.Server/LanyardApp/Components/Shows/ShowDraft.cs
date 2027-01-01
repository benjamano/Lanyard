using System.Text.Json;
using System.Text.Json.Serialization;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Shows;

/// <summary>
/// The Show Studio's working copy of a show's draft: the scene operations the editor offers, and
/// undo. Plain objects only (no database); the page saves <see cref="Scenes"/> through IShowService.
/// New scenes and layers get their ids here, and the service keeps them, so a later save updates
/// the same rows.
/// </summary>
public sealed class ShowDraft
{
    private const int MaxUndo = 50;

    private static readonly JsonSerializerOptions SnapshotOptions = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
    };

    private readonly Stack<string> _undo = new();

    public ShowDraft(IEnumerable<ShowScene> scenes)
    {
        Scenes = [.. scenes.Where(s => s.IsActive).OrderBy(s => s.SortOrder).Select(Detach)];
        Renumber();
    }

    public List<ShowScene> Scenes { get; private set; }

    public bool CanUndo => _undo.Count > 0;

    /// <summary>A copy of the scenes as they are now, to hand to a save while editing carries on.</summary>
    public List<ShowScene> Snapshot() => [.. Scenes.Select(Detach)];

    /// <summary>Call before every change, so Undo can go back to how things were.</summary>
    public void Checkpoint()
    {
        _undo.Push(JsonSerializer.Serialize(Scenes, SnapshotOptions));

        if (_undo.Count > MaxUndo)
        {
            // Stack has no "drop oldest": rebuild without it.
            List<string> kept = [.. _undo.Take(MaxUndo)];
            _undo.Clear();

            foreach (string snapshot in Enumerable.Reverse(kept))
            {
                _undo.Push(snapshot);
            }
        }
    }

    public bool Undo()
    {
        if (!_undo.TryPop(out string? snapshot))
        {
            return false;
        }

        Scenes = JsonSerializer.Deserialize<List<ShowScene>>(snapshot, SnapshotOptions) ?? [];
        return true;
    }

    /// <summary>A fresh scene: a big title on a dark background, ready to type over.</summary>
    public static ShowScene NewScene() => new()
    {
        Id = Guid.NewGuid(),
        Name = null,
        Layout = SceneLayout.Full,
        BackgroundKind = SceneBackgroundKind.Colour,
        BackgroundColour = "#1b2a4a",
        Transition = SceneTransition.Fade,
        TransitionMilliseconds = 600,
        AdvanceKind = SceneAdvanceKind.AfterTime,
        DurationMilliseconds = 10000,
        IsActive = true,
        Layers =
        [
            NewLayer(0, SceneLayerKind.Title),
        ],
    };

    public static ShowSceneLayer NewLayer(int slot, SceneLayerKind kind) => new()
    {
        Id = Guid.NewGuid(),
        Slot = slot,
        Kind = kind,
        IsActive = true,
        SettingsJson = kind switch
        {
            SceneLayerKind.Text => SceneLayerSettingsJson.Serialize(new TextLayerSettings { Text = "Your text here" }),
            SceneLayerKind.Title => SceneLayerSettingsJson.Serialize(new TitleLayerSettings { Title = "Your title", Subtitle = "A line underneath" }),
            SceneLayerKind.Image => SceneLayerSettingsJson.Serialize(new ImageLayerSettings()),
            SceneLayerKind.Video => SceneLayerSettingsJson.Serialize(new VideoLayerSettings()),
            SceneLayerKind.Dashboard => SceneLayerSettingsJson.Serialize(new DashboardLayerSettings()),
            SceneLayerKind.Camera => SceneLayerSettingsJson.Serialize(new CameraLayerSettings()),
            SceneLayerKind.Clock => SceneLayerSettingsJson.Serialize(new ClockLayerSettings()),
            SceneLayerKind.Countdown => SceneLayerSettingsJson.Serialize(new CountdownLayerSettings()),
            SceneLayerKind.QrCode => SceneLayerSettingsJson.Serialize(new QrCodeLayerSettings { Url = "https://", Caption = "Scan me" }),
            SceneLayerKind.Slideshow => SceneLayerSettingsJson.Serialize(new SlideshowLayerSettings()),
            _ => "{}",
        },
    };

    /// <returns>The new scene's index.</returns>
    public int AddScene(int afterIndex)
    {
        int index = Math.Clamp(afterIndex + 1, 0, Scenes.Count);
        Scenes.Insert(index, NewScene());
        Renumber();
        return index;
    }

    /// <returns>The copy's index (straight after the original).</returns>
    public int DuplicateScene(int index)
    {
        ShowScene source = Scenes[index];
        ShowScene copy = Detach(source);
        copy.Id = Guid.NewGuid();
        copy.CuesJson = SceneCues.WithNewIds(source.CuesJson);
        copy.Name = string.IsNullOrWhiteSpace(source.Name) ? null : Truncate($"{source.Name} (copy)", 100);

        foreach (ShowSceneLayer layer in copy.Layers)
        {
            layer.Id = Guid.NewGuid();
        }

        Scenes.Insert(index + 1, copy);
        Renumber();
        return index + 1;
    }

    public void RemoveScene(int index)
    {
        Scenes.RemoveAt(index);
        Renumber();
    }

    public void MoveScene(int from, int to)
    {
        if (from == to || from < 0 || from >= Scenes.Count)
        {
            return;
        }

        ShowScene scene = Scenes[from];
        Scenes.RemoveAt(from);
        Scenes.Insert(Math.Clamp(to, 0, Scenes.Count), scene);
        Renumber();
    }

    /// <summary>
    /// Changes the layout. What was in a slot the new layout still has stays; anything in a slot
    /// it doesn't have moves into a free one, or is dropped if there's no room.
    /// </summary>
    public static void SetLayout(ShowScene scene, SceneLayout layout)
    {
        scene.Layout = layout;
        int slots = SceneLayouts.SlotCount(layout);
        List<ShowSceneLayer> layers = [.. scene.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot)];
        HashSet<int> used = [.. layers.Where(l => l.Slot < slots).Select(l => l.Slot)];

        foreach (ShowSceneLayer layer in layers.Where(l => l.Slot >= slots))
        {
            int free = Enumerable.Range(0, slots).FirstOrDefault(i => !used.Contains(i), -1);

            if (free < 0)
            {
                scene.Layers.Remove(layer);
                continue;
            }

            layer.Slot = free;
            used.Add(free);
        }
    }

    /// <summary>Puts a fresh <paramref name="kind"/> in the slot, or empties it (null).</summary>
    public static void SetSlotKind(ShowScene scene, int slot, SceneLayerKind? kind)
    {
        scene.Layers.RemoveAll(l => l.Slot == slot);

        if (kind is SceneLayerKind k)
        {
            scene.Layers.Add(NewLayer(slot, k));
        }
    }

    public static ShowSceneLayer? LayerIn(ShowScene scene, int slot) =>
        scene.Layers.FirstOrDefault(l => l.IsActive && l.Slot == slot);

    /// <summary>Reads a layer's settings, changes them, and writes them back.</summary>
    public static void Update<T>(ShowSceneLayer layer, Func<T, T> change) where T : new()
    {
        layer.SettingsJson = SceneLayerSettingsJson.Serialize(change(SceneLayerSettingsJson.Deserialize<T>(layer.SettingsJson)));
    }

    private void Renumber()
    {
        for (int i = 0; i < Scenes.Count; i++)
        {
            Scenes[i].SortOrder = i;
        }
    }

    /// <summary>A copy that shares nothing with the service's objects (or with the original).</summary>
    private static ShowScene Detach(ShowScene source) => new()
    {
        Id = source.Id,
        SortOrder = source.SortOrder,
        Name = source.Name,
        Layout = source.Layout,
        BackgroundKind = source.BackgroundKind,
        BackgroundColour = source.BackgroundColour,
        BackgroundFileId = source.BackgroundFileId,
        BackgroundVolume = source.BackgroundVolume,
        BackgroundLoop = source.BackgroundLoop,
        ContinuePreviousBackground = source.ContinuePreviousBackground,
        Transition = source.Transition,
        TransitionMilliseconds = source.TransitionMilliseconds,
        AdvanceKind = source.AdvanceKind,
        DurationMilliseconds = source.DurationMilliseconds,
        AdvanceSettingsJson = source.AdvanceSettingsJson,
        ConditionsJson = source.ConditionsJson,
        CuesJson = source.CuesJson,
        IsActive = true,
        Layers = [.. source.Layers.Where(l => l.IsActive).Select(l => new ShowSceneLayer
        {
            Id = l.Id,
            Slot = l.Slot,
            Kind = l.Kind,
            SettingsJson = l.SettingsJson,
            IsActive = true,
        })],
    };

    private static string Truncate(string text, int max) => text.Length > max ? text[..max] : text;
}
