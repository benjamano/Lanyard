using Lanyard.App.Components.Shows;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>The Show Studio's working copy: scene operations and undo.</summary>
[TestClass]
public class ShowDraftTests
{
    private static ShowDraft Draft(int scenes)
    {
        ShowDraft draft = new([]);

        for (int i = 0; i < scenes; i++)
        {
            draft.AddScene(draft.Scenes.Count - 1);
            draft.Scenes[^1].Name = ((char)('A' + i)).ToString();
        }

        return draft;
    }

    private static string Names(ShowDraft draft) => string.Concat(draft.Scenes.Select(s => s.Name));

    [TestMethod]
    public void ANewScene_IsValidAsItStands()
    {
        Assert.IsTrue(ShowValidator.Validate([ShowDraft.NewScene()]).IsSuccess);
    }

    [TestMethod]
    public void AddScene_GoesStraightAfterTheSelectedOne()
    {
        ShowDraft draft = Draft(3);

        int index = draft.AddScene(0);
        draft.Scenes[index].Name = "X";

        Assert.AreEqual(1, index);
        Assert.AreEqual("AXBC", Names(draft));
        CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, draft.Scenes.Select(s => s.SortOrder).ToArray());
    }

    [TestMethod]
    public void MoveScene_Reorders()
    {
        ShowDraft draft = Draft(4);

        draft.MoveScene(3, 0);

        Assert.AreEqual("DABC", Names(draft));
    }

    [TestMethod]
    public void Duplicate_GivesTheCopyAndItsLayersNewIds()
    {
        ShowDraft draft = Draft(1);

        int index = draft.DuplicateScene(0);

        Assert.AreNotEqual(draft.Scenes[0].Id, draft.Scenes[index].Id);
        Assert.AreNotEqual(draft.Scenes[0].Layers[0].Id, draft.Scenes[index].Layers[0].Id);
        Assert.AreEqual("A (copy)", draft.Scenes[index].Name);
    }

    [TestMethod]
    public void Undo_GoesBackOneChangeAtATime()
    {
        ShowDraft draft = Draft(2);

        draft.Checkpoint();
        draft.RemoveScene(0);
        draft.Checkpoint();
        draft.Scenes[0].Name = "Renamed";

        Assert.IsTrue(draft.Undo());
        Assert.AreEqual("B", Names(draft));
        Assert.IsTrue(draft.Undo());
        Assert.AreEqual("AB", Names(draft));
        Assert.IsFalse(draft.Undo());
    }

    [TestMethod]
    public void Undo_RestoresTheSameIds_SoTheServiceBringsTheRowsBack()
    {
        ShowDraft draft = Draft(2);
        Guid removed = draft.Scenes[0].Id;

        draft.Checkpoint();
        draft.RemoveScene(0);
        draft.Undo();

        Assert.AreEqual(removed, draft.Scenes[0].Id);
    }

    [TestMethod]
    public void SetLayout_MovesLayersFromSlotsThatGoIntoFreeOnes_AndDropsTheRest()
    {
        ShowScene scene = ShowDraft.NewScene();
        ShowDraft.SetLayout(scene, SceneLayout.Grid2x2);
        ShowDraft.SetSlotKind(scene, 3, SceneLayerKind.Text);
        ShowDraft.SetSlotKind(scene, 2, SceneLayerKind.Image);

        ShowDraft.SetLayout(scene, SceneLayout.SplitLeftRight);

        Assert.AreEqual(2, scene.Layers.Count, "one of the two from slots 2 and 3 found room in slot 1");
        CollectionAssert.AreEquivalent(new[] { 0, 1 }, scene.Layers.Select(l => l.Slot).ToArray());
        Assert.IsTrue(ShowValidator.Validate([scene]).IsSuccess || scene.Layers.Any(l => l.Kind == SceneLayerKind.Image), "an empty picture is the only thing left to fill in");
    }

    [TestMethod]
    public void SetSlotKind_ReplacesOrEmptiesTheSlot()
    {
        ShowScene scene = ShowDraft.NewScene();

        ShowDraft.SetSlotKind(scene, 0, SceneLayerKind.Text);
        Assert.AreEqual(SceneLayerKind.Text, ShowDraft.LayerIn(scene, 0)!.Kind);

        ShowDraft.SetSlotKind(scene, 0, null);
        Assert.IsNull(ShowDraft.LayerIn(scene, 0));
    }

    [TestMethod]
    public void Update_ChangesALayersSettings()
    {
        ShowScene scene = ShowDraft.NewScene();
        ShowSceneLayer title = ShowDraft.LayerIn(scene, 0)!;

        ShowDraft.Update<TitleLayerSettings>(title, s => s with { Title = "Hello" });

        Assert.AreEqual("Hello", SceneLayerSettingsJson.Deserialize<TitleLayerSettings>(title.SettingsJson).Title);
    }

    [TestMethod]
    public void TheWorkingCopy_SharesNothingWithWhatItWasMadeFrom()
    {
        ShowScene original = ShowDraft.NewScene();
        original.Name = "Original";

        ShowDraft draft = new([original]);
        draft.Scenes[0].Name = "Changed";
        draft.Scenes[0].Layers[0].SettingsJson = "{}";

        Assert.AreEqual("Original", original.Name);
        Assert.AreNotEqual("{}", original.Layers[0].SettingsJson);
    }
}
