using System.Diagnostics;
using System.Text;
using Lanyard.Application.Services.VideoStreaming;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// This PC has no camera, and Edge only pretends to have one when it's started with a flag the kiosk
// app doesn't pass. So this opens the kiosk's video publisher page itself, with that flag, in place of
// the hidden window the app would open. Everything after that is real: the page, WebRTC and the server.
// It isn't part of the kiosk app, so it carries on through a restart of it.
internal sealed class FakeCamera : IAsyncDisposable
{
    // Plain grey, which comes out the same whichever way a browser turns video into colours.
    public static readonly SKColor Colour = SKColor.Parse("#808080");

    private const string Edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";

    private readonly Process _process;
    private readonly string _folder;

    private FakeCamera(Process process, string folder)
    {
        _process = process;
        _folder = folder;
    }

    // With the network blocking video, it still reaches the server, but has no way to send a picture.
    public static FakeCamera Start(VirtualKioskServer server, Guid clientId, bool videoBlocked = false)
    {
        string folder = Path.Combine(Path.GetTempPath(), "LanyardFakeCamera", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string picture = Path.Combine(folder, "picture.y4m");
        WritePicture(picture);

        // Straight to the server rather than through the cable, so it's the kiosk that loses touch.
        string token = server.Services.GetRequiredService<IVideoStreamTokenService>().IssuePublisherToken(clientId);
        string url = $"http://localhost:{server.Port}/video-publisher/{clientId}?token={Uri.EscapeDataString(token)}";

        ProcessStartInfo start = new(Edge) { UseShellExecute = false };

        foreach (string argument in new[]
        {
            $"--app={url}",
            $"--user-data-dir={Path.Combine(folder, "browser")}",
            "--use-fake-device-for-media-stream",
            $"--use-file-for-fake-video-capture={picture}",
            "--use-fake-ui-for-media-stream",
            "--window-position=-32000,-32000",
            "--window-size=480,360",
            "--no-first-run",
            "--disable-features=WebRtcHideLocalIpsWithMdns",
            "--disable-background-timer-throttling",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding"
        })
        {
            start.ArgumentList.Add(argument);
        }

        if (videoBlocked)
        {
            // The one with "force-" in front is only for cut-down browsers. Edge ignores it.
            start.ArgumentList.Add("--webrtc-ip-handling-policy=disable_non_proxied_udp");
        }

        return new FakeCamera(Process.Start(start)!, folder);
    }

    // As somebody pressing its X would, so the page says goodbye to the server on its way out.
    public void CloseWindow()
    {
        _process.Refresh();

        if (!_process.CloseMainWindow())
        {
            throw new VirtualKioskException("The pretend camera's window couldn't be closed.");
        }
    }

    // As its kiosk losing power would: nobody is told, and the server waits for the page to come back.
    public async Task CutPowerAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CutPowerAsync();

        _process.Dispose();

        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Edge can hold on to a file for a moment. It's only the temp folder.
        }
    }

    // A few frames of raw video, which Edge plays over and over.
    private static void WritePicture(string path)
    {
        const int width = 1280;
        const int height = 720;
        byte[] brightness = new byte[width * height];
        byte[] colour = new byte[width * height / 2];
        Array.Fill(brightness, (byte)126);
        Array.Fill(colour, (byte)128);

        using FileStream file = File.Create(path);
        file.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{width} H{height} F30:1 Ip A1:1 C420\n"));

        for (int frame = 0; frame < 5; frame++)
        {
            file.Write("FRAME\n"u8);
            file.Write(brightness);
            file.Write(colour);
        }
    }
}
