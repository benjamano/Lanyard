using Lanyard.App.Components.Shows;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>The starter gallery, and playing a show's draft on a screen.</summary>
[TestClass]
public class ShowGalleryTests
{
    [TestMethod]
    public void EveryTemplate_SavesAsItStands_WithFreshIds()
    {
        foreach (ShowTemplate template in ShowTemplates.All)
        {
            List<ShowScene> first = template.Scenes();
            List<ShowScene> second = template.Scenes();

            Result<bool> valid = ShowValidator.Validate(first);
            Assert.IsTrue(valid.IsSuccess, $"{template.Name}: {valid.Error}");
            Assert.IsTrue(first.Count > 0, template.Name);
            Assert.AreNotEqual(first[0].Id, second[0].Id, $"{template.Name} makes new ids each time");
            Assert.AreEqual(0, ShowValidator.ReferencedIds(first).FileIds.Count, $"{template.Name} needs no files");
        }
    }

    [TestMethod]
    public void EveryTemplatesTokens_AreRealDataSources()
    {
        HashSet<string> known = [.. ProjectionBindingCatalogue.All.Select(x => x.Key)];

        foreach (ShowTemplate template in ShowTemplates.All)
        {
            foreach (ShowSceneLayer layer in template.Scenes().SelectMany(s => s.Layers))
            {
                foreach (ShowToken token in ShowTokens.Find(layer.SettingsJson))
                {
                    Assert.IsTrue(known.Contains(token.Key), $"{template.Name}: {token.Key}");
                }
            }
        }
    }

    [TestMethod]
    public async Task PlayingTheDraft_ShowsTheUnpublishedChanges_AndAPublishDoesntSwapIntoIt()
    {
        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        Mock<ISystemDbContextFactory> system = new();
        system.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        ShowPublishEvents events = new(NullLogger<ShowPublishEvents>.Instance);
        ShowLocks locks = new();
        ShowConversionService conversion = new(system.Object, locks, events, NullLogger<ShowConversionService>.Instance);
        ShowService shows = new(factory.Object, conversion, locks, events, NullLogger<ShowService>.Instance);

        Guid clientId = Guid.NewGuid();
        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Clients.Add(new Client { Id = clientId, CompanyId = 0, Name = "Kiosk" });
            await ctx.SaveChangesAsync();
        }

        // Never published: only the draft exists.
        Guid showId = (await shows.CreateShowAsync("Draft show", null)).Data!.Id;
        ShowScene scene = ShowDraft.NewScene();
        scene.DurationMilliseconds = 200;
        ShowDraft.Update<TitleLayerSettings>(scene.Layers[0], s => s with { Title = "Work in progress" });
        Assert.IsTrue((await shows.SaveDraftAsync(showId, [scene])).IsSuccess);

        ProjectionProgramRunnerService runner = new(system.Object, new ProjectionBindingResolver([], Mock.Of<ILogger<ProjectionBindingResolver>>()),
            NullLogger<ProjectionProgramRunnerService>.Instance, new LaserGameStatusStore(), conversion, events);

        runner.ExpectTrigger(clientId, 0, showId, ShowTriggerRepeat.LoopUntilStopped, ShowTriggerPriority.Normal, playDraft: true);
        Result<Guid> started = await runner.StartAsync(clientId, 0, showId, false, 0, true);

        Assert.IsTrue(started.IsSuccess, started.Error);
        Assert.AreEqual("Work in progress", SceneLayerSettingsJson.Deserialize<TitleLayerSettings>(runner.GetRunningState(clientId, 0)!.Scenes[0].Layers[0].SettingsJson).Title);

        int revision = runner.GetRunningState(clientId, 0)!.RevisionNumber;
        int sequence = runner.GetRunningState(clientId, 0)!.StepSequence;
        Assert.IsTrue((await shows.PublishAsync(showId, null)).IsSuccess);

        // Several scene boundaries pass (each scene is 200 ms), where a swap would happen.
        await Task.Delay(1000);
        Assert.IsTrue(runner.GetRunningState(clientId, 0)!.StepSequence > sequence + 2);

        Assert.AreEqual(revision, runner.GetRunningState(clientId, 0)!.RevisionNumber, "a preview isn't swapped by a publish");
        runner.Stop(clientId, 0);
    }
}
