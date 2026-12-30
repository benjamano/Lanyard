using Lanyard.Application.Services;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.AudioClips;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Tests.TestUtilities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// What a show's scenes set off, heard from the speakers. The server has only just started, so the
// show's first time round counts as picking up where it was and is quiet: the sound starts on the second.
[TestClass]
[TestCategory(Category)]
public class ShowCuesScenario : VirtualKioskScenario
{
    private static readonly TimeSpan SceneLength = TimeSpan.FromSeconds(3);

    [TestMethod(DisplayName = "Plays a show's music right through, however often the show comes round")]
    public Task Music() => RunAsync(async () =>
    {
        // Longer than the show, so the second song is only ever heard if the first isn't started again.
        TimeSpan songLength = TimeSpan.FromSeconds(10);
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        Guid playlistId = await SavePlaylistAsync(songLength, TestSongs.LowTone, TestSongs.HighTone);

        using SoundRecorder recorder = SoundRecorder.Start();
        await ShowWithCueAsync(clientId, new SceneCue { Id = Guid.NewGuid(), Kind = SceneCueKind.Music, ItemId = playlistId });

        await WaitUntilAsync("the server to be told the second song is playing", TimeSpan.FromSeconds(60),
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.HighTone} Hz"));
        await SeeAsync(SKColors.Teal, "The scene that plays the music, round again");
        await WaitUntilAsync("the server to be told the first song is playing again", songLength * 2,
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.LowTone} Hz"));
        await Task.Delay(TimeSpan.FromSeconds(5));

        StopListening(recorder).AssertPlayedThrough(songLength, TestSongs.LowTone, TestSongs.HighTone, TestSongs.LowTone);
    });

    [TestMethod(DisplayName = "Plays a scene's audio clip each time the scene comes on")]
    public Task Clip() => RunAsync(async () =>
    {
        TimeSpan clipLength = TimeSpan.FromSeconds(1.5);

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        await ChangeAsync(async db =>
        {
            Client client = await db.Clients.SingleAsync(x => x.Id == clientId);
            client.LocationId = ApplicationDbContext.SeedIpswichLocationId;

            // This kiosk app wasn't installed, so it can't tell the server its version, and wouldn't be sent clips.
            client.ReportedClientVersion = AudioClipFormats.MinimumClientVersion;
            await TestFeatures.SwitchOnEverywhereAsync(db);
        });

        Guid clipId = await SaveClipAsync(clipLength);

        using SoundRecorder recorder = SoundRecorder.Start();
        await ShowWithCueAsync(clientId, new SceneCue { Id = Guid.NewGuid(), Kind = SceneCueKind.Clip, ItemId = clipId });
        await SeeAsync(SKColors.Teal, "The scene that plays the clip");

        // Four times round: one quiet, and time for two after that to be heard whole.
        await Task.Delay(SceneLength * 8);

        SoundStretch[] heard = [.. StopListening(recorder).Stretches(TestSongs.LowTone).Where(x => x.Tone is not null)];
        string butHeard = $"but this was heard: {string.Join(", ", heard.AsEnumerable())}";
        Assert.IsGreaterThanOrEqualTo(2, heard.Length, $"The clip should have played each time its scene came on, {butHeard}");
        Assert.AreEqual(clipLength.TotalSeconds, heard[0].Length.TotalSeconds, 0.3, $"The clip should have played right through, {butHeard}");
        Assert.AreEqual((SceneLength * 2).TotalSeconds, (heard[1].Start - heard[0].Start).TotalSeconds, 1.5, $"The clip should have started with its scene, {butHeard}");
    });

    // Two scenes, round and round, the first with the cue.
    private Task ShowWithCueAsync(Guid clientId, SceneCue cue)
    {
        List<ShowScene> scenes = ScenesFrom([new TestScene(SKColors.Teal, "With a cue", SceneLength), new TestScene(SKColors.DarkOrange, "Without", SceneLength)]);
        scenes[0].CuesJson = SceneCues.Serialize([cue]);
        return ShowScenesAsync(clientId, scenes);
    }

    private async Task<Guid> SaveClipAsync(TimeSpan length)
    {
        string path = TestSongs.Create(Path.Combine(Folder, "clips"), TestSongs.LowTone, length);
        await using FileStream stream = File.OpenRead(path);
        FormFile file = new(stream, 0, stream.Length, "file", "horn.mp3") { Headers = new HeaderDictionary(), ContentType = "audio/mpeg" };

        AudioClip clip = Require(await Server.AsAdminAsync(async services =>
        {
            LocationScope scope = Require(await services.GetRequiredService<ICurrentLocationContext>().GetScopeAsync(), "Finding the Admin's location");
            string adminId = await services.GetRequiredService<ApplicationDbContext>().Users.Where(x => x.UserName == "admin").Select(x => x.Id).SingleAsync();

            return await services.GetRequiredService<IAudioClipService>().UploadAsync(scope, file, new AudioClipDetails("Horn", null), adminId);
        }), "Adding the clip");

        return clip.Id;
    }
}
