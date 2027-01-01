using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Lanyard.App.Components.Dashboards;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// A live dashboard redraws all its widgets when a game starts or ends on a kiosk one of them waits
// for, and not for the several status packets a second in between.
[TestClass]
public class DashboardGridRedrawTests
{
    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    // HtmlRenderer never calls OnAfterRender, which is where the grid starts listening.
    private sealed class LiveRenderer(IServiceProvider services, ILoggerFactory loggers) : Renderer(services, loggers)
    {
        private int _gridId;

        public int Redraws { get; private set; }

        // Every piece of text drawn, in order, on the grid or any widget.
        public ConcurrentQueue<string> Words { get; } = [];

        public Action<int>? Drawn { get; init; }

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task ShowAsync(List<DashboardWidget> widgets) => Dispatcher.InvokeAsync(() =>
        {
            _gridId = AssignRootComponentId(InstantiateComponent(typeof(DashboardGrid)));

            return RenderRootComponentAsync(_gridId, ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(DashboardGrid.Widgets)] = widgets,
                [nameof(DashboardGrid.CompanyId)] = (int?)ApplicationDbContext.SeedPlay2DayCompanyId
            }));
        });

        // Runs after whatever the last packet queued.
        public Task<int> WidgetsShownAsync() => Dispatcher.InvokeAsync(WidgetsShown);

        private int WidgetsShown()
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(_gridId);
            return frames.Array.Take(frames.Count).Count(x => x.FrameType == RenderTreeFrameType.Component && x.ComponentType == typeof(DashboardWidgetHost));
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            for (int i = 0; i < renderBatch.UpdatedComponents.Count; i++)
            {
                if (renderBatch.UpdatedComponents.Array[i].ComponentId == _gridId)
                {
                    Redraws++;
                }
            }

            foreach (RenderTreeFrame frame in renderBatch.ReferenceFrames.Array.Take(renderBatch.ReferenceFrames.Count))
            {
                if (frame.FrameType == RenderTreeFrameType.Text)
                {
                    Words.Enqueue(frame.TextContent);
                }
            }

            Drawn?.Invoke(WidgetsShown());

            return Task.CompletedTask;
        }

        protected override void HandleException(Exception exception) => throw new InvalidOperationException("The dashboard failed to render.", exception);
    }

    private static DashboardWidget Text(Guid? shownDuringGamesOn = null) => new TextAreaWidget
    {
        Id = Guid.NewGuid(),
        GridW = 4,
        GridH = 2,
        ShowConditionsJson = shownDuringGamesOn is not Guid kiosk ? null : WidgetShowConditions.Serialize([new AutomationRuleCondition
        {
            ConditionType = AutomationConditionType.ClientGameStatus,
            ParametersJson = AutomationConditionParameters.Serialize(new ClientGameStatusConditionParameters(kiosk, true)),
            IsActive = true
        }])
    };

    private static async Task<Guid> AddKioskAsync()
    {
        Client kiosk = new() { Id = Guid.NewGuid(), Name = "Arena", Notes = "", CreateDate = DateTime.UtcNow, CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId };
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using ApplicationDbContext ctx = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync();
        ctx.Clients.Add(kiosk);
        await ctx.SaveChangesAsync();
        return kiosk.Id;
    }

    [TestMethod]
    public async Task AKioskThatDropsOut_WhileTheDashboardIsOpening_IsNoticed()
    {
        Guid arena = await AddKioskAsync();
        ILaserGameStatusStore store = _factory.Services.GetRequiredService<ILaserGameStatusStore>();
        store.UpdateStatus(arena, new LaserGameStatusDTO { Status = GameStatus.InGame });
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using LiveRenderer dashboard = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>())
        {
            // Drawn, but not told so yet, so it isn't listening.
            Drawn = shown =>
            {
                if (shown == 2)
                {
                    store.RemoveStatus(arena);
                }
            }
        };

        await dashboard.ShowAsync([Text(), Text(shownDuringGamesOn: arena)]);

        Assert.AreEqual(1, await dashboard.WidgetsShownAsync());
    }

    [TestMethod]
    public async Task OnlyAGameStartingOrEnding_RedrawsTheWidgets()
    {
        Guid arena = await AddKioskAsync();
        ILaserGameStatusStore store = _factory.Services.GetRequiredService<ILaserGameStatusStore>();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using LiveRenderer dashboard = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        void Packet(Guid kiosk, GameStatus status) => store.UpdateStatus(kiosk, new LaserGameStatusDTO { Status = status });

        await dashboard.ShowAsync([Text(), Text(shownDuringGamesOn: arena)]);
        Packet(arena, GameStatus.NotStarted);
        Assert.AreEqual(1, await dashboard.WidgetsShownAsync());

        Packet(arena, GameStatus.InGame);
        Assert.AreEqual(2, await dashboard.WidgetsShownAsync(), "The game started.");

        int before = dashboard.Redraws;
        for (int i = 0; i < 20; i++)
        {
            Packet(arena, GameStatus.InGame);
            Packet(Guid.NewGuid(), GameStatus.InGame);
        }

        Assert.AreEqual(2, await dashboard.WidgetsShownAsync());
        Assert.AreEqual(before, dashboard.Redraws, "Nothing on the dashboard could have changed.");

        store.RemoveStatus(arena);
        Assert.AreEqual(1, await dashboard.WidgetsShownAsync(), "The kiosk dropped out.");

        Packet(arena, GameStatus.InGame);
        Assert.AreEqual(2, await dashboard.WidgetsShownAsync(), "It came back, still in the game.");

        Packet(arena, GameStatus.NotStarted);
        Assert.AreEqual(1, await dashboard.WidgetsShownAsync(), "The game ended.");
    }

    [TestMethod]
    public async Task TheLaserClock_WaitsForTheBoxsTime_ThenCountsDown_WithoutRedrawingTheGrid()
    {
        Guid arena = await AddKioskAsync();
        ILaserGameStatusStore store = _factory.Services.GetRequiredService<ILaserGameStatusStore>();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using LiveRenderer dashboard = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        DashboardWidget clock = new ClientZoneLaserGameStatusWidget
        {
            Id = Guid.NewGuid(),
            GridW = 4,
            GridH = 2,
            ClientId = arena,
            ShowTimeLeft = true,
            ShowConditionsJson = Text(shownDuringGamesOn: arena).ShowConditionsJson
        };

        void Packet(int secondsLeft) => store.UpdateStatus(arena, new LaserGameStatusDTO { Status = GameStatus.InGame, TimeRemainingSeconds = secondsLeft, TotalTimeSeconds = 0 });
        List<string> Times() => [.. dashboard.Words.Where(x => Regex.IsMatch(x, @"^\d+:\d\d$"))];

        await dashboard.ShowAsync([Text(), clock]);
        Assert.AreEqual(1, await dashboard.WidgetsShownAsync());

        Packet(0);
        Assert.AreEqual(2, await dashboard.WidgetsShownAsync(), "The game started.");
        int before = dashboard.Redraws;

        await Task.Delay(300);
        Packet(0);
        await Task.Delay(300);
        Assert.IsEmpty(Times(), "The box hasn't given a time yet.");

        Packet(300);

        // Nothing more is sent: the widget counts down by itself.
        DateTime giveUp = DateTime.UtcNow.AddSeconds(15);
        while (Times().Distinct().Count() < 3 && DateTime.UtcNow < giveUp)
        {
            await Task.Delay(50);
        }

        CollectionAssert.AreEqual(new[] { "5:00", "4:59", "4:58" }, Times().Distinct().Take(3).ToList());
        Assert.AreEqual(2, await dashboard.WidgetsShownAsync());
        Assert.AreEqual(before, dashboard.Redraws, "Only the clock's own widget has changed.");
    }
}
