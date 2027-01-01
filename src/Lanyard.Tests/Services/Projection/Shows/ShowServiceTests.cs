using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>Converting old programs into shows, editing drafts and publishing them.</summary>
[TestClass]
public class ShowServiceTests
{
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private ShowConversionService _conversion = null!;
    private ShowService _service = null!;

    [TestInitialize]
    public void Setup()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        Mock<ISystemDbContextFactory> systemFactory = new();
        systemFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        ShowLocks locks = new();
        _conversion = new ShowConversionService(systemFactory.Object, locks, new ShowPublishEvents(NullLogger<ShowPublishEvents>.Instance), NullLogger<ShowConversionService>.Instance);
        _service = new ShowService(factory.Object, _conversion, locks, new ShowPublishEvents(NullLogger<ShowPublishEvents>.Instance), NullLogger<ShowService>.Instance);
    }

    private async Task<Guid> SeedOldProgramAsync(params string[] texts)
    {
        await using ApplicationDbContext ctx = new(_options);

        ProjectionProgramStepTemplate template = new() { Id = Guid.NewGuid(), Name = ProjectionTemplateNames.ShowText, IsActive = true };
        ProjectionProgramStepTemplateParameter parameter = new() { Id = Guid.NewGuid(), TemplateId = template.Id, Name = ProjectionParameterNames.Text, DataType = "String", IsActive = true };
        ProjectionProgram program = new() { Id = Guid.NewGuid(), CompanyId = 1, Name = "Lobby loop", IsActive = true };

        ctx.ProjectionProgramStepTemplates.Add(template);
        ctx.ProjectionProgramStepTemplateParameters.Add(parameter);
        ctx.ProjectionPrograms.Add(program);

        for (int i = 0; i < texts.Length; i++)
        {
            ProjectionProgramStep step = new() { Id = Guid.NewGuid(), ProjectionProgramId = program.Id, TemplateId = template.Id, SortOrder = i, HoldForMilliseconds = 6000, IsActive = true };
            step.ParameterValues.Add(new ProjectionProgramParameterValue { Id = Guid.NewGuid(), ParameterId = parameter.Id, Value = texts[i] });
            ctx.ProjectionProgramSteps.Add(step);
        }

        await ctx.SaveChangesAsync();
        return program.Id;
    }

    private static string TextOf(ShowScene scene) => SceneLayerSettingsJson.Deserialize<TextLayerSettings>(scene.Layers.Single().SettingsJson).Text;

    private static ShowScene NewTextScene(string text) => new()
    {
        Layout = SceneLayout.Full,
        DurationMilliseconds = 4000,
        IsActive = true,
        Layers = [new ShowSceneLayer { Slot = 0, Kind = SceneLayerKind.Text, IsActive = true, SettingsJson = SceneLayerSettingsJson.Serialize(new TextLayerSettings { Text = text }) }],
    };

    [TestMethod]
    public async Task ConvertAllMissing_KeepsTheProgramsIdAndPublishesItsSteps()
    {
        Guid programId = await SeedOldProgramAsync("One", "Two");

        Result<int> converted = await _conversion.ConvertAllMissingAsync();
        Assert.AreEqual(1, converted.Data);

        Result<ShowDetails> show = await _service.GetShowAsync(programId);
        Assert.IsTrue(show.IsSuccess, show.Error);
        Assert.AreEqual(programId, show.Data!.Show.Id);
        Assert.IsNotNull(show.Data.Published);
        Assert.IsFalse(show.Data.HasUnpublishedChanges);
        CollectionAssert.AreEqual(new[] { "One", "Two" }, show.Data.Published!.Scenes.Select(TextOf).ToArray());
        CollectionAssert.AreEqual(new[] { "One", "Two" }, show.Data.Draft.Scenes.Select(TextOf).ToArray());
        Assert.AreEqual(6000, show.Data.Published.Scenes[0].DurationMilliseconds);
    }

    [TestMethod]
    public async Task Cues_ArePublishedWithTheirScene_AndOnlyUseTheCompanysOwn()
    {
        Guid showId = await SeedOldProgramAsync("One");
        await _conversion.ConvertAllMissingAsync();
        (Guid kiosk, Guid otherKiosk, Guid dmxScene, Guid clip, Guid theirClip) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = kiosk, CompanyId = 1, Name = "Arena" });
            ctx.Clients.Add(new Client { Id = otherKiosk, CompanyId = 1, Name = "Lobby" });
            ctx.DmxScenes.Add(new DmxScene { Id = dmxScene, CompanyId = 1, ClientId = kiosk, Name = "Red", IsActive = true, CreateByUserId = "user" });
            ctx.AudioClips.Add(new AudioClip { Id = clip, CompanyId = 1, Name = "Horn", DeleteDate = DateTime.UtcNow });
            ctx.AudioClips.Add(new AudioClip { Id = theirClip, CompanyId = 2, Name = "Theirs" });
            await ctx.SaveChangesAsync();
        }

        SceneCue lights = new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Lights, KioskId = kiosk, ItemId = dmxScene };
        SceneCue sound = new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Clip, ItemId = clip };

        // A clip deleted since doesn't stop the rest of the show being saved.
        Assert.IsNull(await SaveAsync(lights, sound));
        StringAssert.Contains(await SaveAsync(lights with { KioskId = otherKiosk }), "belongs to another kiosk");
        StringAssert.Contains(await SaveAsync(lights with { KioskId = Guid.NewGuid() }), "kiosk a cue uses isn't available");
        StringAssert.Contains(await SaveAsync(sound with { ItemId = theirClip }), "audio clip a cue plays isn't available");
        StringAssert.Contains(await SaveAsync(new SceneCue { Id = Guid.NewGuid(), Kind = SceneCueKind.Music, ItemId = Guid.NewGuid() }), "playlist a cue plays isn't available");

        Assert.IsTrue((await _service.PublishAsync(showId, null)).IsSuccess);
        ShowDetails show = (await _service.GetShowAsync(showId)).Data!;
        CollectionAssert.AreEqual(new[] { lights, sound }, SceneCues.Parse(show.Published!.Scenes.Single().CuesJson));

        async Task<string?> SaveAsync(params SceneCue[] cues)
        {
            ShowScene scene = NewTextScene("One");
            scene.CuesJson = SceneCues.Serialize(cues);
            return (await _service.SaveDraftAsync(showId, [scene])).Error;
        }
    }

    [TestMethod]
    public async Task ConvertAllMissing_RunTwice_ConvertsOnce()
    {
        await SeedOldProgramAsync("One");

        Assert.AreEqual(1, (await _conversion.ConvertAllMissingAsync()).Data);
        Assert.AreEqual(0, (await _conversion.ConvertAllMissingAsync()).Data);

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(2, await ctx.ShowRevisions.CountAsync());
    }

    [TestMethod]
    public async Task GetShow_ConvertsAProgramThatWasMissed()
    {
        Guid programId = await SeedOldProgramAsync("Late");

        Result<ShowDetails> show = await _service.GetShowAsync(programId);

        Assert.IsTrue(show.IsSuccess, show.Error);
        Assert.AreEqual("Late", TextOf(show.Data!.Published!.Scenes.Single()));
    }

    [TestMethod]
    public async Task EnsureConverted_WithReplace_RebuildsFromTheSteps()
    {
        Guid programId = await SeedOldProgramAsync("Before");
        await _conversion.ConvertAllMissingAsync();

        await using (ApplicationDbContext ctx = new(_options))
        {
            ProjectionProgramParameterValue value = await ctx.Set<ProjectionProgramParameterValue>().SingleAsync();
            value.Value = "After";
            await ctx.SaveChangesAsync();
        }

        await _conversion.EnsureConvertedAsync(programId, replace: true);

        Result<ShowDetails> show = await _service.GetShowAsync(programId);
        Assert.AreEqual("After", TextOf(show.Data!.Published!.Scenes.Single()));
        Assert.IsTrue(show.Data.Published.RevisionNumber > 1);
    }

    [TestMethod]
    public async Task SaveDraft_DoesntChangeWhatScreensPlay_UntilPublished()
    {
        Guid programId = await SeedOldProgramAsync("Live");
        ShowDetails before = (await _service.GetShowAsync(programId)).Data!;

        List<ShowScene> scenes = [.. before.Draft.Scenes, NewTextScene("New")];
        Result<ShowRevision> saved = await _service.SaveDraftAsync(programId, scenes);
        Assert.IsTrue(saved.IsSuccess, saved.Error);

        ShowDetails draftOnly = (await _service.GetShowAsync(programId)).Data!;
        Assert.IsTrue(draftOnly.HasUnpublishedChanges);
        Assert.AreEqual(1, draftOnly.Published!.Scenes.Count);
        Assert.AreEqual(2, draftOnly.Draft.Scenes.Count);
        Assert.AreEqual(before.Draft.Scenes[0].Id, draftOnly.Draft.Scenes[0].Id, "a kept scene keeps its id");

        Result<ShowRevision> published = await _service.PublishAsync(programId, "user-1");
        Assert.IsTrue(published.IsSuccess, published.Error);

        ShowDetails after = (await _service.GetShowAsync(programId)).Data!;
        Assert.IsFalse(after.HasUnpublishedChanges);
        CollectionAssert.AreEqual(new[] { "Live", "New" }, after.Published!.Scenes.Select(TextOf).ToArray());
        Assert.AreEqual("user-1", after.Published.PublishedByUserId);
        Assert.IsTrue(after.Published.RevisionNumber > before.Published!.RevisionNumber);

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(1, await ctx.ShowRevisions.CountAsync(r => r.ProjectionProgramId == programId && r.IsActive && r.State == ShowRevisionState.Published));
        Assert.AreEqual(1, await ctx.ShowRevisions.CountAsync(r => r.ProjectionProgramId == programId && r.State == ShowRevisionState.Superseded));
    }

    [TestMethod]
    public async Task SaveDraft_ReordersAndRemovesScenes()
    {
        Guid programId = await SeedOldProgramAsync("A", "B", "C");
        List<ShowScene> scenes = (await _service.GetShowAsync(programId)).Data!.Draft.Scenes;

        // C, A (B removed)
        scenes[2].SortOrder = 0;
        scenes[0].SortOrder = 1;

        Result<ShowRevision> saved = await _service.SaveDraftAsync(programId, [scenes[2], scenes[0]]);
        Assert.IsTrue(saved.IsSuccess, saved.Error);

        ShowDetails show = (await _service.GetShowAsync(programId)).Data!;
        CollectionAssert.AreEqual(new[] { "C", "A" }, show.Draft.Scenes.Select(TextOf).ToArray());
    }

    [TestMethod]
    public async Task SaveDraft_RefusesAnInvalidScene()
    {
        Guid programId = await SeedOldProgramAsync("A");
        ShowScene bad = NewTextScene("x");
        bad.DurationMilliseconds = 0;

        Result<ShowRevision> saved = await _service.SaveDraftAsync(programId, [bad]);

        Assert.IsFalse(saved.IsSuccess);
        StringAssert.Contains(saved.Error, "Scene 1");
    }

    [TestMethod]
    public async Task SaveDraft_RefusesAnotherCompanysDashboard()
    {
        Guid programId = await SeedOldProgramAsync("A");
        Guid otherDashboard = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Dashboards.Add(new Dashboard { Id = otherDashboard, CompanyId = 2, Name = "Theirs" });
            await ctx.SaveChangesAsync();
        }

        ShowScene scene = NewTextScene("x");
        scene.Layers[0].Kind = SceneLayerKind.Dashboard;
        scene.Layers[0].SettingsJson = SceneLayerSettingsJson.Serialize(new DashboardLayerSettings { DashboardId = otherDashboard });

        Result<ShowRevision> saved = await _service.SaveDraftAsync(programId, [scene]);

        Assert.IsFalse(saved.IsSuccess);
    }

    [TestMethod]
    public async Task Publish_RefusesAShowWithNoScenes()
    {
        Result<ProjectionProgram> created = await _service.CreateShowAsync("Empty", null);
        Assert.IsTrue(created.IsSuccess, created.Error);

        Result<ShowRevision> published = await _service.PublishAsync(created.Data!.Id, null);

        Assert.IsFalse(published.IsSuccess);
    }

    [TestMethod]
    public async Task CreateShow_StartsWithAnEmptyUnpublishedDraft()
    {
        Result<ProjectionProgram> created = await _service.CreateShowAsync("  Party room  ", "For parties");

        ShowDetails show = (await _service.GetShowAsync(created.Data!.Id)).Data!;
        Assert.AreEqual("Party room", show.Show.Name);
        Assert.AreEqual(0, show.Draft.Scenes.Count);
        Assert.IsNull(show.Published);
        Assert.IsTrue(show.HasUnpublishedChanges);
    }

    [TestMethod]
    public async Task Duplicate_CopiesTheDraftUnpublished()
    {
        Guid programId = await SeedOldProgramAsync("A", "B");

        Result<ProjectionProgram> copy = await _service.DuplicateShowAsync(programId, "Copy");
        Assert.IsTrue(copy.IsSuccess, copy.Error);

        ShowDetails show = (await _service.GetShowAsync(copy.Data!.Id)).Data!;
        Assert.AreEqual("Copy", show.Show.Name);
        Assert.IsNull(show.Published);
        CollectionAssert.AreEqual(new[] { "A", "B" }, show.Draft.Scenes.Select(TextOf).ToArray());
    }

    [TestMethod]
    public async Task Discard_PutsTheDraftBackToThePublishedScenes()
    {
        Guid programId = await SeedOldProgramAsync("A");
        ShowDetails before = (await _service.GetShowAsync(programId)).Data!;
        await _service.SaveDraftAsync(programId, [NewTextScene("Changed")]);

        Result<ShowRevision> discarded = await _service.DiscardDraftAsync(programId);
        Assert.IsTrue(discarded.IsSuccess, discarded.Error);

        ShowDetails after = (await _service.GetShowAsync(programId)).Data!;
        Assert.IsFalse(after.HasUnpublishedChanges);
        Assert.AreEqual("A", TextOf(after.Draft.Scenes.Single()));
        Assert.AreEqual(before.Published!.Id, after.Published!.Id);
    }

    [TestMethod]
    public async Task Rename_RefusesABlankName()
    {
        Guid programId = await SeedOldProgramAsync("A");

        Assert.IsFalse((await _service.RenameShowAsync(programId, " ", null)).IsSuccess);
        Assert.IsTrue((await _service.RenameShowAsync(programId, "Front window", "Desc")).IsSuccess);
        Assert.AreEqual("Front window", (await _service.GetShowAsync(programId)).Data!.Show.Name);
    }

    [TestMethod]
    public async Task SaveDraft_RefusesAFileInTheRecycleBin()
    {
        Guid programId = await SeedOldProgramAsync("A");
        Guid file = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.FileMetadata.Add(new FileMetadata { Id = file, CompanyId = 1, FileName = "promo.mp4", FilePath = "x/promo.mp4", IsActive = false });
            await ctx.SaveChangesAsync();
        }

        ShowScene scene = NewTextScene("x");
        scene.BackgroundKind = SceneBackgroundKind.Video;
        scene.BackgroundFileId = file;

        Assert.IsFalse((await _service.SaveDraftAsync(programId, [scene])).IsSuccess);
    }

    [TestMethod]
    public async Task Publish_RefusesADeletedShow()
    {
        Guid programId = await SeedOldProgramAsync("A");
        await _service.GetShowAsync(programId);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ProjectionProgram program = await ctx.ProjectionPrograms.SingleAsync();
            program.IsActive = false;
            await ctx.SaveChangesAsync();
        }

        Assert.IsFalse((await _service.PublishAsync(programId, null)).IsSuccess);
    }

    [TestMethod]
    public async Task SaveDraft_KeepsTheIdsTheEditorGaveNewScenes_SoTheNextSaveUpdatesThem()
    {
        Guid programId = await SeedOldProgramAsync("A");
        List<ShowScene> scenes = (await _service.GetShowAsync(programId)).Data!.Draft.Scenes;

        ShowScene added = NewTextScene("New");
        added.Id = Guid.NewGuid();
        added.Layers[0].Id = Guid.NewGuid();
        added.SortOrder = 1;

        Assert.IsTrue((await _service.SaveDraftAsync(programId, [.. scenes, added])).IsSuccess);
        Assert.IsTrue((await _service.SaveDraftAsync(programId, [.. scenes, added])).IsSuccess, "saving again doesn't add it twice");

        ShowDetails show = (await _service.GetShowAsync(programId)).Data!;
        Assert.AreEqual(2, show.Draft.Scenes.Count);
        Assert.AreEqual(added.Id, show.Draft.Scenes[1].Id);
        Assert.AreEqual(added.Layers[0].Id, show.Draft.Scenes[1].Layers[0].Id);
    }

    [TestMethod]
    public async Task SaveDraft_BringsBackASceneThatWasRemoved_WhenUndoSendsItAgain()
    {
        Guid programId = await SeedOldProgramAsync("A", "B");
        List<ShowScene> scenes = (await _service.GetShowAsync(programId)).Data!.Draft.Scenes;

        Assert.IsTrue((await _service.SaveDraftAsync(programId, [scenes[1]])).IsSuccess);
        Assert.IsTrue((await _service.SaveDraftAsync(programId, scenes)).IsSuccess);

        ShowDetails show = (await _service.GetShowAsync(programId)).Data!;
        CollectionAssert.AreEqual(new[] { "A", "B" }, show.Draft.Scenes.Select(TextOf).ToArray());
        Assert.AreEqual(scenes[0].Id, show.Draft.Scenes[0].Id);
    }

    [TestMethod]
    public async Task Summaries_SayWhatsPublished()
    {
        Guid converted = await SeedOldProgramAsync("A");
        await _service.GetShowAsync(converted);
        Result<ProjectionProgram> fresh = await _service.CreateShowAsync("Brand new", null);

        List<ShowSummary> summaries = (await _service.GetShowSummariesAsync()).Data!;

        ShowSummary published = summaries.Single(s => s.Id == converted);
        Assert.IsNotNull(published.PublishedUtc);
        Assert.IsFalse(published.HasUnpublishedChanges);
        Assert.AreEqual(1, published.SceneCount);

        ShowSummary draftOnly = summaries.Single(s => s.Id == fresh.Data!.Id);
        Assert.IsNull(draftOnly.PublishedUtc);
        Assert.IsTrue(draftOnly.HasUnpublishedChanges);
    }

    [TestMethod]
    public async Task GetShow_MakesADraftFromThePublishedRevision_WhenThereIsNone()
    {
        Guid programId = await SeedOldProgramAsync("A");
        await _service.GetShowAsync(programId);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ShowRevision draft = await ctx.ShowRevisions.SingleAsync(r => r.State == ShowRevisionState.Draft);
            draft.IsActive = false;
            await ctx.SaveChangesAsync();
        }

        Result<ShowDetails> show = await _service.GetShowAsync(programId);

        Assert.IsTrue(show.IsSuccess, show.Error);
        Assert.AreEqual("A", TextOf(show.Data!.Draft.Scenes.Single()));
        Assert.IsFalse(show.Data.HasUnpublishedChanges);
    }
}
