using System.Text.Json;
using System.Threading.Channels;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.Projection;
using Microsoft.Extensions.Logging;

namespace Lanyard.Client.ProjectionPrograms.Offline;

/// <summary>
/// Plays one screen's cached show while the kiosk can't reach the server. The kiosk-side
/// counterpart of the server's ProjectionProgramRunnerService: same order, times and repeat rules
/// (both use ProjectionSequence), but no pause or skip, since nobody can send those while offline.
/// It always starts at the first scene; when the server comes back it picks up its own run.
///
/// With a manifest from a server with shows it plays whole scenes, drawn by the same show player
/// the server's kiosk page uses; with one from an older server, the text and video steps.
/// </summary>
public sealed class OfflineProjectionRunner(ProjectionWindow window, KioskOfflineDisplayDTO display, OfflineMedia media, ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    // What the player reports about the current scene's video: its length, and when it ends.
    private readonly Channel<PlayerReport> _reports = Channel.CreateUnbounded<PlayerReport>();

    private sealed record PlayerReport(string Type, int Sequence, double Value);

    private static readonly TimeSpan MinimumVideoScene = TimeSpan.FromSeconds(2);

    public void Start()
    {
        window.OfflineMessageReceived += OnPlayerMessage;
        _ = Task.Run(() => RunAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts.Cancel();
    }

    public void Dispose()
    {
        window.OfflineMessageReceived -= OnPlayerMessage;
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            window.PostOfflineMessage(new { type = "theme", dark = display.IsDarkTheme }, isTheme: true);

            if (media.Format >= KioskOfflineFormats.Scenes)
            {
                await PlayScenesAsync(token);
            }
            else
            {
                await PlayStepsAsync(token);
            }
        }
        catch (OperationCanceledException)
        {
            // Handing back to the server.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Offline: playback failed on display {DisplayIndex}", display.DisplayIndex);
        }
    }

    private async Task PlayScenesAsync(CancellationToken token)
    {
        List<KioskOfflineSceneDTO> scenes = OfflineCachePlanner.PlayableScenes(display, media.CachedFileIds);

        if (scenes.Count == 0)
        {
            ShowIdle();
            return;
        }

        logger.LogInformation("Offline: playing {ProgramName} on display {DisplayIndex} ({SceneCount} scenes)", display.ProgramName, display.DisplayIndex, scenes.Count);

        Dictionary<string, string> urls = media.Urls();
        int index = 0;
        int completedPasses = 0;
        int sequence = 0;

        while (!token.IsCancellationRequested)
        {
            KioskOfflineSceneDTO scene = scenes[index];
            ProjectionStepPosition next = ProjectionSequence.Advance(index, scenes.Count, completedPasses, display.RepeatInfinitely, display.RepeatNumberOfTimes);

            // A held copy sends nothing, so what's on screen stays, as online. One that moves on when
            // its video ends is sent all the same: it draws the same thing, and the player keeps the
            // video playing and watches it for this scene.
            if (!scene.Hold || scene.UntilVideoEnds || sequence == 0)
            {
                sequence++;

                window.PostOfflineMessage(new
                {
                    type = "scene",
                    sequence,
                    scene,
                    next = next.Finished ? null : scenes[next.Index],
                    files = urls,
                });
            }

            if (scene.UntilVideoEnds)
            {
                DateTime started = DateTime.UtcNow;

                await WaitForVideoEndAsync(sequence, token);

                // A video that fails straight away reports its end at once: don't spin through the show.
                TimeSpan shown = DateTime.UtcNow - started;

                if (shown < MinimumVideoScene)
                {
                    await Task.Delay(MinimumVideoScene - shown, token);
                }
            }
            else
            {
                await Task.Delay(ProjectionSequence.EffectiveHold(scene.DurationMilliseconds), token);
            }

            if (next.Finished)
            {
                // A show that runs out of repeats stays on its last scene, as online.
                logger.LogInformation("Offline: {ProgramName} on display {DisplayIndex} finished its repeats", display.ProgramName, display.DisplayIndex);
                return;
            }

            index = next.Index;
            completedPasses = next.CompletedPasses;
        }
    }

    // Until the player says the video ended or failed, or it never loads, or it overruns its length.
    private async Task WaitForVideoEndAsync(int sequence, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow + OfflineVideoEndWait.LoadTimeout;

        // The player reports the length again whenever it changes; the limit is set from the
        // first known length (or the first report that it isn't known), not moved on each time.
        bool loaded = false;
        bool lengthKnown = false;

        while (true)
        {
            TimeSpan left = deadline - DateTime.UtcNow;

            if (left <= TimeSpan.Zero)
            {
                logger.LogInformation("Offline: gave up waiting for the video to end on display {DisplayIndex}", display.DisplayIndex);
                return;
            }

            using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(left);

            PlayerReport report;

            try
            {
                report = await _reports.Reader.ReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                continue;
            }

            // Left over from an earlier scene.
            if (report.Sequence != sequence)
            {
                continue;
            }

            switch (report.Type)
            {
                case "VideoLoaded":
                    bool known = double.IsFinite(report.Value) && report.Value > 0;

                    if (!loaded || (known && !lengthKnown))
                    {
                        deadline = DateTime.UtcNow + OfflineVideoEndWait.AfterLoaded(report.Value);
                        loaded = true;
                        lengthKnown = known;
                    }

                    break;

                case "VideoEnded":
                    return;
            }
        }
    }

    // The show player reports through window.chrome.webview.postMessage (see player.js).
    private void OnPlayerMessage(JsonElement message)
    {
        try
        {
            if (message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("type", out JsonElement type)
                && message.TryGetProperty("sequence", out JsonElement sequence) && sequence.TryGetInt32(out int number))
            {
                double value = message.TryGetProperty("value", out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
                _reports.Writer.TryWrite(new PlayerReport(type.GetString() ?? string.Empty, number, value));
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Offline: ignoring an unreadable message from the player");
        }
    }

    private void ShowIdle()
    {
        logger.LogInformation("Offline: nothing on display {DisplayIndex} can play offline, showing the idle screen", display.DisplayIndex);
        window.PostOfflineMessage(new { type = "idle" });
    }

    private async Task PlayStepsAsync(CancellationToken token)
    {
        List<KioskOfflineStepDTO> steps = OfflineCachePlanner.PlayableSteps(display, media.CachedFileIds);

        if (steps.Count == 0)
        {
            ShowIdle();
            return;
        }

        logger.LogInformation("Offline: playing {ProgramName} on display {DisplayIndex} ({StepCount} steps)", display.ProgramName, display.DisplayIndex, steps.Count);

        int index = 0;
        int completedPasses = 0;

        while (!token.IsCancellationRequested)
        {
            KioskOfflineStepDTO step = steps[index];

            object? message = ToMessage(step);

            // A Delay step sends nothing, so the previous step stays on screen, as online.
            if (message != null)
            {
                window.PostOfflineMessage(message);
            }

            await Task.Delay(ProjectionSequence.EffectiveHold(step.HoldForMilliseconds), token);

            ProjectionStepPosition next = ProjectionSequence.Advance(index, steps.Count, completedPasses, display.RepeatInfinitely, display.RepeatNumberOfTimes);

            if (next.Finished)
            {
                logger.LogInformation("Offline: {ProgramName} on display {DisplayIndex} finished its repeats", display.ProgramName, display.DisplayIndex);
                return;
            }

            index = next.Index;
            completedPasses = next.CompletedPasses;
        }
    }

    private static object? ToMessage(KioskOfflineStepDTO step)
    {
        return step.TemplateName switch
        {
            ProjectionTemplateNames.ShowText => new { type = "text", text = step.Text ?? string.Empty },
            ProjectionTemplateNames.PlayVideo => new
            {
                type = "video",
                src = $"https://{ProjectionWindow.OfflineMediaHost}/{IKioskOfflineCache.VideoFileName(step.VideoFileId!.Value)}",
                loop = step.VideoShouldRepeat,
                volume = step.VideoVolume,
            },
            _ => null,
        };
    }
}
