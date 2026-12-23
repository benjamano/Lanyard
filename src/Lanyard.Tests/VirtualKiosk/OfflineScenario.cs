using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class OfflineScenario : VirtualKioskScenario
{
    private static readonly SKColor Blue = SKColor.Parse("#1B4F9C");
    private static readonly SKColor Orange = SKColor.Parse("#C2571A");

    [TestMethod(DisplayName = "Network goes down: keeps its show and music going, then goes back to the server")]
    public Task NetworkDown() => RunAsync(async () =>
    {
        (KioskProcess kiosk, Guid clientId) = await StartWithASavedShowAsync();

        // Long enough that the first song is still going when the kiosk notices the network is down.
        TimeSpan songLength = TimeSpan.FromSeconds(55);
        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);

        int beforeTheOutage = kiosk.Output.Count;
        DateTime unplugged = DateTime.UtcNow;
        Cable.Unplug();

        await kiosk.Output.WaitForAsync("playing cached content", TimeSpan.FromSeconds(90), beforeTheOutage);
        Note($"Switched to its saved show {(DateTime.UtcNow - unplugged).TotalSeconds:0} seconds after the network went down (set to wait 10 once it notices).");

        await SeeAsync(Blue, "Network down: the saved show, first scene");
        await SeeAsync(Orange, "Network down: the saved show, second scene");
        await SeeAsync(Blue, "Network down: round to the first scene again");
        await kiosk.Output.WaitForAsync("Offline music: playing cached song", songLength + TimeSpan.FromSeconds(30), beforeTheOutage);

        int beforeTheReturn = kiosk.Output.Count;
        DateTime pluggedIn = DateTime.UtcNow;
        Cable.PlugIn();

        await kiosk.Output.WaitForAsync("handing the screens back", TimeSpan.FromSeconds(90), beforeTheReturn);
        await WaitUntilConnectedAsync(clientId);
        await SeeAsync(Orange, "Network back: the show, from the server again");
        Note($"Back on the server's show {(DateTime.UtcNow - pluggedIn).TotalSeconds:0} seconds after the network came back.");

        // The song that was playing finishes, and what follows it is the server's choice again.
        await kiosk.Output.WaitForAsync("Received LOAD command", songLength + TimeSpan.FromSeconds(30), beforeTheReturn);
        await Task.Delay(TimeSpan.FromSeconds(5));

        StopListening(recorder).AssertPlayedThrough(songLength, TestSongs.LowTone, TestSongs.HighTone, TestSongs.LowTone);
    });

    // While the network is down but the kiosk hasn't noticed, nobody is choosing what to play next:
    // the kiosk still leaves it to a server that can't hear it.
    [Ignore("The kiosk app gets this wrong: OfflineMusicService takes the silence for a venue with its music off, and it stays off until somebody presses play, even once the network is back. Take this off with the fix.")]
    [TestMethod(DisplayName = "Song ends before the kiosk notices the network is down: the music comes back with the saved show")]
    public Task SongEndsUnnoticed() => RunAsync(async () =>
    {
        (KioskProcess kiosk, Guid clientId) = await StartWithASavedShowAsync();

        // It takes the kiosk at least 15 seconds to notice.
        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, TimeSpan.FromSeconds(12), TestSongs.LowTone, TestSongs.HighTone);

        int beforeTheOutage = kiosk.Output.Count;
        Cable.Unplug();
        await kiosk.Output.WaitForAsync("playing cached content", TimeSpan.FromSeconds(90), beforeTheOutage);
        await Task.Delay(TimeSpan.FromSeconds(8));

        SoundStretch last = StopListening(recorder).Stretches(TestSongs.LowTone, TestSongs.HighTone)[^1];
        Assert.IsNotNull(last.Tone, $"Eight seconds after the kiosk went over to what it has saved, there was still no music: {last}");
    });

    // The kiosk carries on choosing the songs until it has been connected for ten seconds, but the
    // server chooses too from the moment it's back. A song that ends in between has both after it.
    [Ignore("The kiosk app gets this wrong: the server and OfflineMusicService both start the next song on one player, which crashes, and more often than not the music stops there. Take this off with the fix.")]
    [TestMethod(DisplayName = "Network comes back just before a song ends: one song follows it and plays on")]
    public Task SongEndsAsNetworkReturns() => RunAsync(async () =>
    {
        (KioskProcess kiosk, Guid clientId) = await StartWithASavedShowAsync();

        TimeSpan songLength = TimeSpan.FromSeconds(40);
        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);
        DateTime songEnds = DateTime.UtcNow + songLength;

        int beforeTheOutage = kiosk.Output.Count;
        Cable.Cut();
        await kiosk.Output.WaitForAsync("playing cached content", TimeSpan.FromSeconds(30), beforeTheOutage);

        // It tries again every five seconds or so, so it's back a few seconds before the song ends.
        await WaitUntilTimeAsync(songEnds - TimeSpan.FromSeconds(9));
        Cable.PlugIn();
        await WaitUntilConnectedAsync(clientId);

        if (DateTime.UtcNow > songEnds)
        {
            throw new VirtualKioskException("The kiosk only reconnected after the song had ended, so this couldn't show what happens when it's before.");
        }

        await WaitUntilTimeAsync(songEnds + TimeSpan.FromSeconds(8));

        StopListening(recorder).AssertPlayedThrough(songLength, TestSongs.LowTone, TestSongs.HighTone);

        // Two songs started at once can still leave one of them playing, but only by luck.
        Assert.IsFalse(kiosk.Output.Contains("Playback stopped unexpectedly"), "The player crashed as the next song started, though the music survived it.");
    });

    // A paired kiosk with its show on, a saved copy of it, and only ten seconds to wait without a
    // server before going over to that.
    private async Task<(KioskProcess Kiosk, Guid ClientId)> StartWithASavedShowAsync()
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().UpdateOfflineFallbackSettingsAsync(clientId, enabled: true, offlineAfterSeconds: 10, cacheLimitMb: 512)),
            "Saving the offline settings");

        int beforeTheShow = kiosk.Output.Count;
        await ShowAsync(clientId, new TestScene(Blue, "Laser tag", TimeSpan.FromSeconds(5)), new TestScene(Orange, "Party food", TimeSpan.FromSeconds(5)));
        await SeeAsync(Blue, "Before: the show, from the server");
        await kiosk.Output.WaitForAsync("Offline cache: synced manifest", TimeSpan.FromSeconds(60), beforeTheShow);

        return (kiosk, clientId);
    }
}
