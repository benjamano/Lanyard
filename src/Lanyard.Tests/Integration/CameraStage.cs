using Lanyard.Application.Services;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Moq;

namespace Lanyard.Tests.Integration;

internal static class CameraStage
{
    // One request for a camera. Nothing happens to it until the test says so.
    internal sealed class Ask(string camera, IVideoViewerHandle viewer)
    {
        public string Camera => camera;
        public IVideoViewerHandle Viewer => viewer;
        public Guid SessionId { get; } = Guid.NewGuid();
        public TaskCompletionSource<Result<Guid>> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class FakeBrowser : IJSRuntime, IJSObjectReference
    {
        private readonly Dictionary<string, TaskCompletionSource> _held = [];

        // Each call's name, and the session it was about.
        public List<string> Calls { get; } = [];

        public TaskCompletionSource HoldNext(string call) =>
            _held[call] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add($"{identifier} {args?.OfType<Guid>().Cast<Guid?>().FirstOrDefault()}".Trim());

            if (_held.Remove(identifier, out TaskCompletionSource? held))
            {
                await held.Task;
            }

            object? answer = typeof(TValue) == typeof(IJSObjectReference) ? this
                : typeof(TValue) == typeof(string) ? "answer"
                : typeof(TValue) == typeof(int[]) ? new[] { 1920, 1080 }
                : null;

            return answer is null ? default! : (TValue)answer;
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

// Shows a camera component on its own, with the test standing in for its browser, the server's
// camera sessions and the clock.
internal sealed class CameraStage<TComponent> : IAsyncDisposable where TComponent : IComponent
{
    private readonly IServiceScope _scope;
    private readonly PageRenderer _renderer;
    private readonly HeldTime _time = new();
    private readonly Dictionary<Guid, TaskCompletionSource> _heldEnds = [];
    private readonly Dictionary<Guid, TaskCompletionSource> _heldReplies = [];

    public CameraStage(CustomWebApplicationFactory factory, Guid kiosk)
    {
        Mock<IClientService> clients = new();
        clients.Setup(x => x.GetClientFromIdAsync(kiosk)).ReturnsAsync(Result<Client?>.Ok(new Client { Id = kiosk, Name = "Kiosk" }));

        Mock<IVideoStreamSignalingService> signaling = new();
        signaling.Setup(x => x.CreateStaffSessionAsync(kiosk, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IVideoViewerHandle>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, string camera, bool _, int _, int _, IVideoViewerHandle viewer, CancellationToken _) => AskFor(camera, viewer));
        signaling.Setup(x => x.CreateSessionAsync(kiosk, It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IVideoViewerHandle>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid _, string? _, string camera, bool _, int _, int _, IVideoViewerHandle viewer, CancellationToken _) => AskFor(camera, viewer));
        signaling.Setup(x => x.EndSessionAsync(It.IsAny<Guid>()))
            .Returns((Guid sessionId) => _heldEnds.TryGetValue(sessionId, out TaskCompletionSource? held) ? held.Task : Task.CompletedTask);

        signaling.Setup(x => x.ViewerSendAnswerAsync(It.IsAny<Guid>(), It.IsAny<string>()))
            .Returns((Guid sessionId, string _) => _heldReplies.TryGetValue(sessionId, out TaskCompletionSource? held) ? held.Task : Task.CompletedTask);

        _scope = factory.Services.CreateScope();
        Services services = new(_scope.ServiceProvider, new Dictionary<Type, object>
        {
            [typeof(IClientService)] = clients.Object,
            [typeof(IVideoStreamSignalingService)] = signaling.Object,
            [typeof(IJSRuntime)] = Browser,
            [typeof(TimeProvider)] = _time
        });
        _renderer = new PageRenderer(services, _scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
    }

    public CameraStage.FakeBrowser Browser { get; } = new();

    public List<CameraStage.Ask> Asks { get; } = [];

    // Once it's been shown.
    public TComponent Component => (TComponent)_renderer.Component!;

    // The first time this puts the component on the page; after that it changes its settings.
    public async Task ShowAsync(Dictionary<string, object?> parameters)
    {
        await _renderer.ShowAsync(ParameterView.FromDictionary(parameters));
        await SettleAsync();
    }

    public async Task<CameraStage.Ask> AskedAsync(string camera)
    {
        for (int i = 0; i < 100; i++)
        {
            if (Asks.ToList().FirstOrDefault(x => x.Camera == camera) is CameraStage.Ask ask)
            {
                return ask;
            }

            await Task.Delay(50);
        }

        throw new InvalidOperationException($"The {camera} camera was never asked for.");
    }

    public async Task AnswerAsync(CameraStage.Ask ask)
    {
        ask.Answer.SetResult(Result<Guid>.Ok(ask.SessionId));
        await SettleAsync();
    }

    public async Task GoLiveAsync(CameraStage.Ask ask)
    {
        await AnswerAsync(ask);
        await ConnectAsync(ask);
    }

    // The camera's offer arrives, and the video then gets through the network. A camera can do that
    // before the call that asked for it is answered.
    public async Task ConnectAsync(CameraStage.Ask ask)
    {
        await OfferAsync(ask);
        await BrowserSaysAsync("OnViewerConnected", ask);
    }

    public async Task OfferAsync(CameraStage.Ask ask)
    {
        await ask.Viewer.ReceiveOfferAsync(ask.SessionId, "offer");
        await SettleAsync();
    }

    // Not awaited to its end, as that can be held up. By name, as the browser does it.
    public async Task BrowserSaysAsync(string method, CameraStage.Ask ask)
    {
        _ = (Task)typeof(TComponent).GetMethod(method)!.Invoke(Component, [ask.SessionId])!;
        await SettleAsync();
    }

    // Ending this session hangs until the test lets it go, as it does when the camera's page has gone.
    public TaskCompletionSource HoldEnd(CameraStage.Ask ask) =>
        _heldEnds[ask.SessionId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    // This page's reply to the camera's offer hangs until the test lets it go.
    public TaskCompletionSource HoldReply(CameraStage.Ask ask) =>
        _heldReplies[ask.SessionId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    // The 30 seconds a camera is given and the pause before a retry, in the order they started.
    public async Task EndWaitAsync(int index)
    {
        _time.End(index);
        await SettleAsync();
    }

    // Lets everything that can carry on do so.
    public async Task SettleAsync()
    {
        for (int i = 0; i < 10; i++)
        {
            await _renderer.Dispatcher.InvokeAsync(() => { });
            await Task.Delay(20);
        }
    }

    public bool ShowsPicture() => _renderer.Any(x => x.FrameType == RenderTreeFrameType.Attribute && x.AttributeName == "class"
        && x.AttributeValue is string css && css.StartsWith("live-camera-video") && !css.Contains("live-camera-hidden"));

    public bool ShowsStarting() => _renderer.Any(x => x.FrameType == RenderTreeFrameType.Component && x.ComponentType == typeof(FluentSpinner));

    public bool Says(string text) => _renderer.AnyWithin(x => x.FrameType == RenderTreeFrameType.Text && x.TextContent.Contains(text));

    public bool ShowsMessage() => _renderer.Any(x => x.FrameType == RenderTreeFrameType.Component && x.ComponentType == typeof(FluentText));

    // Takes it off the page, which is what a show does with a camera when its scene ends.
    public ValueTask RemoveAsync() => _renderer.DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        await _renderer.DisposeAsync();
        _scope.Dispose();
    }

    private Task<Result<Guid>> AskFor(string camera, IVideoViewerHandle viewer)
    {
        CameraStage.Ask ask = new(camera, viewer);
        Asks.Add(ask);
        return ask.Answer.Task;
    }

    // The app's own services, with some swapped.
    private sealed class Services(IServiceProvider app, Dictionary<Type, object> swapped) : IServiceProvider
    {
        public object? GetService(Type type) => swapped.GetValueOrDefault(type) ?? app.GetService(type);
    }

    // A wait only ends when the test says so.
    private sealed class HeldTime : TimeProvider
    {
        private readonly List<Action> _waits = [];

        public void End(int index) => _waits[index]();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _waits.Add(() => callback(state));
            return base.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    // Unlike HtmlRenderer, this runs OnAfterRender, which is where cameras are started.
    private sealed class PageRenderer(IServiceProvider services, ILoggerFactory loggers) : Renderer(services, loggers)
    {
        private IComponent? _component;

        public IComponent? Component => _component;

        private int _root;

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task ShowAsync(ParameterView parameters) => Dispatcher.InvokeAsync(() =>
        {
            if (_component is null)
            {
                _component = InstantiateComponent(typeof(TComponent));
                _root = AssignRootComponentId(_component);
                _ = RenderRootComponentAsync(_root, parameters);
            }
            else
            {
                _ = _component.SetParametersAsync(parameters);
            }
        });

        public bool Any(Func<RenderTreeFrame, bool> matches) => Dispatcher.InvokeAsync(() =>
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(_root);
            return frames.Array.Take(frames.Count).Any(matches);
        }).GetAwaiter().GetResult();

        // In the parts it's made of as well.
        public bool AnyWithin(Func<RenderTreeFrame, bool> matches) =>
            Dispatcher.InvokeAsync(() => AnyWithin(_root, matches)).GetAwaiter().GetResult();

        private bool AnyWithin(int componentId, Func<RenderTreeFrame, bool> matches)
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(componentId);
            return frames.Array.Take(frames.Count).Any(x => matches(x) || (x.FrameType == RenderTreeFrameType.Component && AnyWithin(x.ComponentId, matches)));
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) => throw new InvalidOperationException("The page failed.", exception);
    }
}
