using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Tests.Services.Projection.Shows;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

/// <summary>The manifest's whole scenes, for the kiosk's offline scene player (format 2).</summary>
[TestClass]
public class KioskOfflineScenesTests
{
    private const int CompanyId = 7;

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _showId = Guid.NewGuid();
    private readonly Guid _video = Guid.NewGuid();
    private readonly Guid _picture = Guid.NewGuid();
    private readonly Guid _otherPicture = Guid.NewGuid();
    private DbContextOptions<ApplicationDbContext> _options = null!;

    [TestInitialize]
    public void Setup()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    }

    private KioskOfflineManifestService Service()
    {
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        Mock<ISystemDbContextFactory> system = new();
        system.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        return new KioskOfflineManifestService(factory.Object, new TestClock(new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc)), TestShowConversion.Real(system.Object), NullLogger<KioskOfflineManifestService>.Instance);
    }

    private async Task SeedAsync(params ShowScene[] scenes)
    {
        await using ApplicationDbContext ctx = new(_options);

        ctx.Clients.Add(new Client { Id = _clientId, CompanyId = CompanyId, Name = "Arena kiosk", ProjectionCacheLimitMb = 1024 });
        ctx.FileMetadata.AddRange(
            new FileMetadata { Id = _video, CompanyId = CompanyId, FileName = "intro.mp4", FilePath = "intro.mp4", FileSize = 5_000_000, ContentType = "video/mp4" },
            new FileMetadata { Id = _picture, CompanyId = CompanyId, FileName = "logo.png", FilePath = "logo.png", FileSize = 20_000, ContentType = "image/png" },
            new FileMetadata { Id = _otherPicture, CompanyId = CompanyId + 1, FileName = "theirs.jpg", FilePath = "theirs.jpg", FileSize = 10_000, ContentType = "image/jpeg" });
        ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = _showId, CompanyId = CompanyId, Name = "Arena loop", IsActive = true });

        for (int i = 0; i < scenes.Length; i++)
        {
            scenes[i].SortOrder = i;
        }

        ctx.ShowRevisions.Add(new ShowRevision
        {
            Id = Guid.NewGuid(), ProjectionProgramId = _showId, State = ShowRevisionState.Published, RevisionNumber = 1, IsActive = true,
            Scenes = [.. scenes],
        });
        ctx.ClientProjectionSettings.Add(new ClientProjectionSettings
        {
            Id = Guid.NewGuid(), ClientId = _clientId, ProjectionProgramId = _showId, DisplayIndex = 0, Width = 1920, Height = 1080, RepeatInfinitely = true, IsActive = true,
        });

        await ctx.SaveChangesAsync();
    }

    private static ShowScene Scene(string name, SceneLayout layout = SceneLayout.Full, params ShowSceneLayer[] layers) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Layout = layout,
        BackgroundKind = SceneBackgroundKind.Colour,
        BackgroundColour = "#1b2a4a",
        Transition = SceneTransition.Fade,
        TransitionMilliseconds = 600,
        DurationMilliseconds = 8000,
        IsActive = true,
        Layers = [.. layers],
    };

    private static ShowSceneLayer Layer<T>(int slot, SceneLayerKind kind, T settings) => new()
    {
        Id = Guid.NewGuid(), Slot = slot, Kind = kind, IsActive = true, SettingsJson = SceneLayerSettingsJson.Serialize(settings),
    };

    private async Task<KioskOfflineManifestDTO> ManifestAsync()
    {
        var result = await Service().BuildManifestAsync(_clientId);
        Assert.IsTrue(result.IsSuccess, result.Error);
        return result.Data!;
    }

    [TestMethod]
    public async Task Scenes_CarryLayoutsTextAndTheirLook_WithTokensAsFallbacks()
    {
        await SeedAsync(Scene("Welcome", SceneLayout.SplitLeftRight,
            Layer(0, SceneLayerKind.Title, new TitleLayerSettings { Title = "Hi {party.child-name|superstar}!", Subtitle = "Have fun", Align = SceneTextAlign.Left, Colour = "#ffd166" }),
            Layer(1, SceneLayerKind.Text, new TextLayerSettings { Text = "Top score: {game.top-score-today|none yet}", Size = SceneTextSize.Large })));

        KioskOfflineManifestDTO manifest = await ManifestAsync();
        KioskOfflineSceneDTO scene = manifest.Displays.Single().Scenes.Single();

        Assert.AreEqual(KioskOfflineFormats.Scenes, manifest.Format);
        Assert.AreEqual("split", scene.Layout);
        Assert.AreEqual("fade", scene.Transition);
        Assert.AreEqual(8000, scene.DurationMilliseconds);
        Assert.AreEqual("#1b2a4a", scene.BackgroundColour);

        KioskOfflineLayerDTO title = scene.Layers[0];
        Assert.AreEqual("title", title.Kind);
        Assert.AreEqual("Hi superstar!", title.Text);
        Assert.AreEqual("Have fun", title.Subtitle);
        Assert.AreEqual("left", title.Align);
        Assert.AreEqual("#ffd166", title.Colour);

        Assert.AreEqual("Top score: none yet", scene.Layers[1].Text);
        Assert.AreEqual("large", scene.Layers[1].Size);
    }

    [TestMethod]
    public async Task Scenes_CarryClocksCountdownsAndQrCodes()
    {
        await SeedAsync(Scene("Smart", SceneLayout.Grid2x2,
            Layer(0, SceneLayerKind.Clock, new ClockLayerSettings { Format = SceneClockFormat.TimeWithSeconds, Label = "The time now" }),
            Layer(1, SceneLayerKind.Countdown, new CountdownLayerSettings { Target = new TimeOnly(10, 30), Label = "Doors open in", DoneText = "Come on in!" }),
            Layer(2, SceneLayerKind.QrCode, new QrCodeLayerSettings { Url = "https://example.com/book", Caption = "Book a party" }),
            Layer(3, SceneLayerKind.QrCode, new QrCodeLayerSettings { Url = "javascript:alert(1)" })));

        List<KioskOfflineLayerDTO> layers = (await ManifestAsync()).Displays.Single().Scenes.Single().Layers;

        Assert.AreEqual("seconds", layers[0].ClockFormat);
        Assert.AreEqual("The time now", layers[0].Text);
        Assert.AreEqual("10:30", layers[1].CountdownTarget);
        Assert.AreEqual("Come on in!", layers[1].DoneText);
        StringAssert.StartsWith(layers[2].Image, "data:image/png;base64,");
        Assert.AreEqual("Book a party", layers[2].Text);
        Assert.AreEqual(3, layers.Count, "A QR code with no web address and no caption has nothing to show.");
    }

    [TestMethod]
    public async Task Pictures_AreListedAsMedia_AndAnotherCompanysAreLeftOut()
    {
        ShowScene scene = Scene("Pictures", SceneLayout.SplitLeftRight,
            Layer(0, SceneLayerKind.Image, new ImageLayerSettings { FileId = _picture, Fit = SceneImageFit.Contain }),
            Layer(1, SceneLayerKind.Slideshow, new SlideshowLayerSettings { FileIds = [_otherPicture, _picture], SecondsEach = 1 }));
        scene.BackgroundKind = SceneBackgroundKind.Image;
        scene.BackgroundFileId = _picture;
        await SeedAsync(scene);

        KioskOfflineManifestDTO manifest = await ManifestAsync();
        KioskOfflineSceneDTO offline = manifest.Displays.Single().Scenes.Single();

        Assert.AreEqual(_picture, offline.BackgroundImageId);
        Assert.AreEqual("contain", offline.Layers[0].Fit);
        CollectionAssert.AreEqual(new[] { _picture }, offline.Layers[1].FileIds, "Only the company's own pictures go into the slideshow.");
        Assert.AreEqual(2, offline.Layers[1].SecondsEach, "Slideshows are held to at least 2 seconds a picture, as online.");

        KioskOfflineMediaDTO media = manifest.Media.Single();
        Assert.AreEqual(_picture, media.FileId);
        Assert.AreEqual($"{_picture:N}.png", media.FileName);
        Assert.AreEqual(20_000, media.SizeBytes);

        KioskOfflineManifestService service = Service();
        Assert.IsTrue((await service.IsFileInManifestAsync(_clientId, _picture)).Data, "A kiosk may download the pictures its scenes use.");
        Assert.IsFalse((await service.IsFileInManifestAsync(_clientId, _otherPicture)).Data);
    }

    [TestMethod]
    public async Task DashboardsAndCameras_AreDropped_AndASceneOfOnlyThoseIsLeftOut()
    {
        Guid dashboard = Guid.NewGuid();
        await SeedAsync(
            Scene("Mixed", SceneLayout.SplitLeftRight,
                Layer(0, SceneLayerKind.Dashboard, new DashboardLayerSettings { DashboardId = dashboard }),
                Layer(1, SceneLayerKind.Text, new TextLayerSettings { Text = "Scores" })),
            Scene("Only a dashboard", SceneLayout.Full,
                Layer(0, SceneLayerKind.Dashboard, new DashboardLayerSettings { DashboardId = dashboard })),
            Scene("Only a camera", SceneLayout.Full,
                Layer(0, SceneLayerKind.Camera, new CameraLayerSettings { VideoDevice = "x+cam" })));

        List<KioskOfflineSceneDTO> scenes = (await ManifestAsync()).Displays.Single().Scenes;

        Assert.AreEqual("Mixed", scenes.Single().Name);
        Assert.AreEqual(1, scenes[0].Layers.Single().Slot, "The text stays in its own slot; the dashboard's is left empty.");
    }

    [TestMethod]
    public async Task ConditionalAndGameScenes_AreLeftOut()
    {
        ShowScene conditional = Scene("Party only", SceneLayout.Full, Layer(0, SceneLayerKind.Text, new TextLayerSettings { Text = "Party!" }));
        conditional.ConditionsJson = "[{\"conditionType\":7}]";
        ShowScene game = Scene("Game", SceneLayout.Full, Layer(0, SceneLayerKind.Text, new TextLayerSettings { Text = "Waiting" }));
        game.AdvanceKind = SceneAdvanceKind.GameEvent;

        await SeedAsync(Scene("Always", SceneLayout.Full, Layer(0, SceneLayerKind.Text, new TextLayerSettings { Text = "Hello" })), conditional, game);

        CollectionAssert.AreEqual(new[] { "Always" }, (await ManifestAsync()).Displays.Single().Scenes.Select(s => s.Name).ToArray());
    }

    [TestMethod]
    public async Task AVideoEndsScene_MarksTheVideoThatEndsIt_AndPlaysItOnce()
    {
        ShowScene scene = Scene("Intro", SceneLayout.PictureInPicture,
            Layer(0, SceneLayerKind.Video, new VideoLayerSettings { FileId = _video, Volume = 70, Loop = true }));
        scene.AdvanceKind = SceneAdvanceKind.VideoEnds;
        await SeedAsync(scene);

        KioskOfflineManifestDTO manifest = await ManifestAsync();
        KioskOfflineSceneDTO offline = manifest.Displays.Single().Scenes.Single();
        KioskOfflineLayerDTO video = offline.Layers.Single();

        Assert.IsTrue(offline.UntilVideoEnds);
        Assert.IsTrue(video.ReportsEnd);
        Assert.IsFalse(video.Loop, "The video that ends the scene plays once.");
        Assert.AreEqual(70, video.Volume);
        Assert.AreEqual($"{_video:N}.mp4", manifest.Media.Single().FileName, "Videos keep the name older kiosks cached them under.");
    }

    [TestMethod]
    public async Task AVideoEndsScene_WhoseVideoIsGone_IsLeftOut()
    {
        ShowScene scene = Scene("Intro", SceneLayout.Full,
            Layer(0, SceneLayerKind.Video, new VideoLayerSettings { FileId = Guid.NewGuid() }));
        scene.AdvanceKind = SceneAdvanceKind.VideoEnds;
        await SeedAsync(scene, Scene("Next", SceneLayout.Full, Layer(0, SceneLayerKind.Text, new TextLayerSettings { Text = "Hi" })));

        CollectionAssert.AreEqual(new[] { "Next" }, (await ManifestAsync()).Displays.Single().Scenes.Select(s => s.Name).ToArray());
    }

    [TestMethod]
    public async Task AHeldCopyOfAVideoScene_HoldsIt_AndAChangedOneCarriesTheVideoOn()
    {
        ShowScene video = Scene("Video", SceneLayout.Full);
        video.BackgroundKind = SceneBackgroundKind.Video;
        video.BackgroundFileId = _video;

        ShowScene held = Scene("Video", SceneLayout.Full);
        held.BackgroundKind = SceneBackgroundKind.Video;
        held.BackgroundFileId = _video;
        held.ContinuePreviousBackground = true;

        ShowScene captioned = Scene("Captioned", SceneLayout.LowerThird, Layer(1, SceneLayerKind.Text, new TextLayerSettings { Text = "Next game soon" }));
        captioned.BackgroundKind = SceneBackgroundKind.Video;
        captioned.BackgroundFileId = _video;
        captioned.ContinuePreviousBackground = true;

        await SeedAsync(video, held, captioned);

        List<KioskOfflineSceneDTO> scenes = (await ManifestAsync()).Displays.Single().Scenes;

        Assert.IsFalse(scenes[0].Hold);
        Assert.IsTrue(scenes[1].Hold);
        Assert.IsFalse(scenes[2].Hold);
        Assert.IsTrue(scenes[2].ContinueBackground);
        Assert.AreEqual(_video, scenes[2].BackgroundVideoId);
    }

    [TestMethod]
    public async Task OldKiosksSteps_AreStillSentAlongside()
    {
        await SeedAsync(Scene("Hello", SceneLayout.Full, Layer(0, SceneLayerKind.Text, new TextLayerSettings { Text = "Hello" })));

        KioskOfflineDisplayDTO display = (await ManifestAsync()).Displays.Single();

        Assert.AreEqual("Hello", display.Steps.Single().Text);
    }
}
