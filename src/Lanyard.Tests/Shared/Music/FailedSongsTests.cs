using Lanyard.Shared.Music;

namespace Lanyard.Tests.Shared.Music;

[TestClass]
public class FailedSongsTests
{
    private static readonly TimeSpan NotAtAll = TimeSpan.Zero;

    private readonly FailedSongs _songs = new(wait: TimeSpan.FromMilliseconds(20));

    [TestMethod]
    public async Task SongThatFails_IsFollowedByTheNext()
    {
        Assert.AreEqual(AfterFailedSong.NextSong, await _songs.FailedAsync(NotAtAll));
    }

    [TestMethod]
    public async Task ThirdInARow_GivesUp_ThenStartsAgain()
    {
        await _songs.FailedAsync(NotAtAll);
        await _songs.FailedAsync(NotAtAll);
        Assert.AreEqual(AfterFailedSong.GiveUp, await _songs.FailedAsync(NotAtAll));

        // Somebody pressed Play afterwards.
        Assert.AreEqual(AfterFailedSong.NextSong, await _songs.FailedAsync(NotAtAll));
    }

    [TestMethod]
    public async Task MusicHeardInBetween_StartsTheCountAgain()
    {
        await _songs.FailedAsync(NotAtAll);
        await _songs.FailedAsync(NotAtAll);
        _songs.MusicHeard();

        Assert.AreEqual(AfterFailedSong.NextSong, await _songs.FailedAsync(NotAtAll));
        Assert.AreEqual(AfterFailedSong.NextSong, await _songs.FailedAsync(NotAtAll));
        Assert.AreEqual(AfterFailedSong.GiveUp, await _songs.FailedAsync(NotAtAll));
    }

    // Damaged part of the way through, so people did hear music.
    [TestMethod]
    public async Task SongsThatPlayedForAWhile_NeverGiveUp()
    {
        for (int i = 0; i < 6; i++)
        {
            Assert.AreEqual(AfterFailedSong.NextSong, await _songs.FailedAsync(TimeSpan.FromMinutes(1)));
        }
    }

    [TestMethod]
    public async Task StoppedOrStartedMeanwhile_LeavesItAlone()
    {
        Task<AfterFailedSong> next = _songs.FailedAsync(NotAtAll);
        _songs.SomebodyChose();

        Assert.AreEqual(AfterFailedSong.Nothing, await next);
    }

    [TestMethod]
    public async Task ShortSong_IsFollowedByTheNext_UnlessSomebodyChose()
    {
        Assert.IsTrue(await _songs.ShortSongEndedAsync(TimeSpan.FromMilliseconds(5)));

        Task<bool> next = _songs.ShortSongEndedAsync(TimeSpan.FromMilliseconds(5));
        _songs.SomebodyChose();
        Assert.IsFalse(await next);
    }

    // The server takes a second "song ended" within two seconds for the same one, and ignores it.
    [TestMethod]
    public void WaitsLongerThanTheServerIgnoresRepeatsFor()
    {
        Assert.IsGreaterThan(TimeSpan.FromSeconds(2), FailedSongs.DefaultWait);
    }
}
