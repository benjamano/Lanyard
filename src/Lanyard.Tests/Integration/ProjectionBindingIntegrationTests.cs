using Lanyard.App.Components.Kiosk.Show;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Data-bound projection parameters through the real DI container and the real kiosk component.
[TestClass]
public class ProjectionBindingIntegrationTests
{
    private CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
    }

    // A key in the catalogue with no registered source saves fine and silently shows its fallback
    // for ever - the same silent-dispatch trap as dashboard widgets and automation actions.
    [TestMethod]
    public void EveryCatalogueKey_HasExactlyOneRegisteredSource()
    {
        List<string> registered = [.. _factory.Services.GetServices<IProjectionBindingSource>().Select(s => s.Key)];

        CollectionAssert.AreEquivalent(ProjectionBindingCatalogue.All.Select(x => x.Key).ToList(), registered);
    }

    // What a kiosk with sign-in keeps back until somebody signs in.
    [TestMethod]
    public void WithoutNames_LeavesOutEverySourceThatShowsAName_AndNothingElse()
    {
        List<IProjectionBindingSource> sources = [.. _factory.Services.GetServices<IProjectionBindingSource>()];
        IReadOnlyDictionary<string, string> left = ProjectionBindingCatalogue.WithoutNames(sources.ToDictionary(x => x.Key, _ => "x"))!;

        CollectionAssert.AreEquivalent(sources.Where(x => x is not PartyBindingSource { ShowsName: true }).Select(x => x.Key).ToList(), left.Keys.ToList());
        Assert.HasCount(sources.Count - 2, left);
    }

    [TestMethod]
    public void RunnerAndResolver_ResolveFromTheContainer()
    {
        Assert.IsNotNull(_factory.Services.GetRequiredService<IProjectionBindingResolver>());
        Assert.IsNotNull(_factory.Services.GetRequiredService<IProjectionProgramRunnerService>());
    }

    [TestMethod]
    public async Task SceneText_RendersALiveValueAsEncodedText()
    {
        ShowScene scene = new()
        {
            Id = Guid.NewGuid(),
            Layout = SceneLayout.LowerThird,
            Layers =
            [
                new ShowSceneLayer
                {
                    Id = Guid.NewGuid(),
                    Slot = 1,
                    Kind = SceneLayerKind.Text,
                    SettingsJson = SceneLayerSettingsJson.Serialize(new TextLayerSettings { Text = $"Top: {ShowTokens.Token(ProjectionBindingKeys.TopScoreToday, "Fallback")}" })
                }
            ]
        };

        Dictionary<string, string> boundValues = new() { [ProjectionBindingKeys.TopScoreToday] = "<script>alert('x')</script> Gun 7" };

        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ParameterView parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(SceneStage.Scene)] = scene,
                [nameof(SceneStage.ShowId)] = Guid.NewGuid(),
                [nameof(SceneStage.BoundValues)] = boundValues
            });

            return (await renderer.RenderComponentAsync<SceneStage>(parameters)).ToHtmlString();
        });

        Assert.IsFalse(html.Contains("<script>"), html);
        StringAssert.Contains(html, "&lt;script&gt;");
        StringAssert.Contains(html, "Gun 7");
        StringAssert.Contains(html, "show-layout-lower-third");
        StringAssert.Contains(html, "show-slot-1");
    }

    [TestMethod]
    public async Task SceneText_ShowsTheTokensFallback_WithNoLiveValue()
    {
        ShowScene scene = new()
        {
            Id = Guid.NewGuid(),
            Layout = SceneLayout.Full,
            Layers =
            [
                new ShowSceneLayer
                {
                    Id = Guid.NewGuid(),
                    Slot = 0,
                    Kind = SceneLayerKind.Title,
                    SettingsJson = SceneLayerSettingsJson.Serialize(new TitleLayerSettings { Title = "Happy birthday {party.child-name|superstar}!", Subtitle = "Enjoy" })
                }
            ]
        };

        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ParameterView parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(SceneStage.Scene)] = scene,
                [nameof(SceneStage.ShowId)] = Guid.NewGuid(),
            });

            return (await renderer.RenderComponentAsync<SceneStage>(parameters)).ToHtmlString();
        });

        StringAssert.Contains(html, "Happy birthday superstar!");
        StringAssert.Contains(html, "Enjoy");
    }
}
