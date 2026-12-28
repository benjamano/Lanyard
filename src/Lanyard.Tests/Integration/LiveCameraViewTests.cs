using Lanyard.App.Components.Clients;
using Lanyard.Application.Services;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Integration;

[TestClass]
public class LiveCameraViewTests
{
    // Tidying up after a camera that didn't respond can take a minute, if its page has gone. Somebody
    // picking another camera meanwhile must keep that one's picture.
    [TestMethod]
    [Timeout(60_000)]
    public async Task CameraThatNeverResponded_LeavesTheNextOnesPictureAlone()
    {
        Guid clientId = Guid.NewGuid();
        Guid firstSession = Guid.NewGuid();
        Guid secondSession = Guid.NewGuid();
        TaskCompletionSource tidyingUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource tidied = new();
        TaskCompletionSource secondAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Mock<IClientService> clients = new();
        clients.Setup(x => x.GetClientFromIdAsync(clientId)).ReturnsAsync(Result<Client?>.Ok(new Client { Id = clientId, Name = "Kiosk" }));

        Mock<IVideoStreamSignalingService> signaling = new();
        signaling.Setup(x => x.CreateStaffSessionAsync(clientId, "First", It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IVideoViewerHandle>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Guid>.Ok(firstSession));
        signaling.Setup(x => x.CreateStaffSessionAsync(clientId, "Second", It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IVideoViewerHandle>(), It.IsAny<CancellationToken>()))
            .Callback(() => secondAsked.TrySetResult())
            .ReturnsAsync(Result<Guid>.Ok(secondSession));
        signaling.Setup(x => x.EndSessionAsync(firstSession))
            .Callback(() => tidyingUp.TrySetResult())
            .Returns(tidied.Task);

        HeldTime time = new();
        using CustomWebApplicationFactory factory = new();
        factory.CreateClient();
        using IServiceScope scope = factory.Services.CreateScope();
        Services services = new(scope.ServiceProvider, new Dictionary<Type, object>
        {
            [typeof(IClientService)] = clients.Object,
            [typeof(IVideoStreamSignalingService)] = signaling.Object,
            [typeof(IJSRuntime)] = new Browser(),
            [typeof(TimeProvider)] = time
        });
        await using PageRenderer renderer = new(services, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        LiveCameraView view = await renderer.ShowAsync<LiveCameraView>(Camera(clientId, "First"));
        time.EndFirstWait();
        await tidyingUp.Task;

        await renderer.Dispatcher.InvokeAsync(() => view.SetParametersAsync(Camera(clientId, "Second")));
        await secondAsked.Task;
        await view.ReceiveOfferAsync(secondSession, "offer");
        Assert.IsTrue(renderer.ShowsPicture(), "The second camera's picture never started.");

        tidied.SetResult();
        await Task.Delay(500);

        Assert.IsTrue(renderer.ShowsPicture(), "The first camera's \"didn't respond\" replaced the second one's picture.");
    }

    private static ParameterView Camera(Guid clientId, string name) => ParameterView.FromDictionary(new Dictionary<string, object?>
    {
        [nameof(LiveCameraView.SourceClientId)] = clientId,
        [nameof(LiveCameraView.DeviceName)] = name
    });

    // The app's own services, with some swapped.
    private sealed class Services(IServiceProvider app, Dictionary<Type, object> swapped) : IServiceProvider
    {
        public object? GetService(Type type) => swapped.GetValueOrDefault(type) ?? app.GetService(type);
    }

    // The view waits 30 seconds for each camera. Here a wait only ends when the test says so.
    private sealed class HeldTime : TimeProvider
    {
        private readonly List<Action> _waits = [];

        public void EndFirstWait() => _waits[0]();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _waits.Add(() => callback(state));
            return base.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class Browser : IJSRuntime, IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            object? answer = typeof(TValue) == typeof(IJSObjectReference) ? this : typeof(TValue) == typeof(string) ? "answer" : null;
            return ValueTask.FromResult(answer is null ? default! : (TValue)answer);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Unlike HtmlRenderer, this runs OnAfterRender, which is where the view starts its camera.
    private sealed class PageRenderer(IServiceProvider services, ILoggerFactory loggers) : Renderer(services, loggers)
    {
        private int _root;

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task<TComponent> ShowAsync<TComponent>(ParameterView parameters) where TComponent : IComponent => Dispatcher.InvokeAsync(() =>
        {
            IComponent component = InstantiateComponent(typeof(TComponent));
            _root = AssignRootComponentId(component);
            _ = RenderRootComponentAsync(_root, parameters);
            return (TComponent)component;
        });

        public bool ShowsPicture() => Dispatcher.InvokeAsync(() =>
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(_root);
            string video = frames.Array.Take(frames.Count)
                .Where(x => x.FrameType == RenderTreeFrameType.Attribute && x.AttributeName == "class")
                .Select(x => x.AttributeValue as string ?? string.Empty)
                .Single(x => x.StartsWith("live-camera-video"));

            return !video.Contains("live-camera-hidden");
        }).GetAwaiter().GetResult();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) => throw new InvalidOperationException("The page failed.", exception);
    }
}
