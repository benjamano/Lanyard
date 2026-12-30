using Lanyard.Application.Services;
using Lanyard.Shared.Music;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Music;

[TestClass]
public class NextSongChooserTests
{
    [TestMethod]
    public void ASongEndingWhileConnected_IsToldToTheServerOnce()
    {
        NextSongChooser chooser = new();

        chooser.SongEnded();

        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true), "The same song end mustn't be sent twice.");

        chooser.ServerTold();

        Assert.IsFalse(chooser.SongEndWaiting);
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void NothingHasEnded_ThereIsNothingToDo()
    {
        NextSongChooser chooser = new();

        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true));
        Assert.IsFalse(chooser.SongEndWaiting);
    }

    [TestMethod]
    public void ASongEndingWhileTheServerIsAway_IsToldWhenItComesBack()
    {
        // A server release, or a short drop: the kiosk never goes offline.
        NextSongChooser chooser = new();

        chooser.SongEnded();

        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: false));
        Assert.IsTrue(chooser.SongEndWaiting);

        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void TellingTheServerFails_TheSongKeepsWaiting_AndIsToldOnTheNextConnection()
    {
        NextSongChooser chooser = new();

        chooser.SongEnded();
        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));

        chooser.ServerNotTold();

        Assert.IsTrue(chooser.SongEndWaiting);
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: false));
        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void ASongEndingBeforeTheKioskNoticesTheNetworkIsDown_StartsASavedSongOnceOffline()
    {
        // The kiosk still believes it is connected, so it tries the server; that fails when the
        // connection is found dead. Going offline must then start the music again.
        NextSongChooser chooser = new();

        chooser.SongEnded();
        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
        chooser.ServerNotTold();

        Assert.IsTrue(chooser.GoOffline(playingNow: false));
        Assert.AreEqual(NextSongAction.PlaySavedSong, chooser.Next(canTellServer: false));

        chooser.SongStarted();

        Assert.IsFalse(chooser.SongEndWaiting);
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: false));
    }

    [TestMethod]
    public void GoingOfflineWhileASongPlays_TheKioskPicksWhatFollowsIt()
    {
        NextSongChooser chooser = new();

        Assert.IsTrue(chooser.GoOffline(playingNow: true));
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: false), "The song playing carries on.");

        chooser.SongEnded();

        Assert.AreEqual(NextSongAction.PlaySavedSong, chooser.Next(canTellServer: false));
    }

    [TestMethod]
    public void GoingOfflineWithTheMusicOff_StaysQuiet()
    {
        NextSongChooser chooser = new();

        Assert.IsFalse(chooser.GoOffline(playingNow: false));
        Assert.IsFalse(chooser.KioskChooses);
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: false));
    }

    [TestMethod]
    public void ASongEndingJustAfterTheConnectionReturns_IsOnlyTheKiosksToFollow()
    {
        // Connected again, but the kiosk hasn't handed back yet. Telling the server as well used
        // to load two songs at once.
        NextSongChooser chooser = new();
        chooser.GoOffline(playingNow: true);

        chooser.SongEnded();

        Assert.AreEqual(NextSongAction.PlaySavedSong, chooser.Next(canTellServer: true));
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true), "One saved song per song that ended.");
    }

    [TestMethod]
    public void AfterHandingBack_TheServerPicksAgain()
    {
        NextSongChooser chooser = new();
        chooser.GoOffline(playingNow: true);
        chooser.SongEnded();
        chooser.Next(canTellServer: false);
        chooser.SongStarted();

        Assert.IsTrue(chooser.BackOnline());
        Assert.IsFalse(chooser.KioskChooses);
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true), "The saved song playing is left to finish.");

        chooser.SongEnded();

        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void HandingBackWhenTheKioskWasNotPicking_SaysSo()
    {
        NextSongChooser chooser = new();
        chooser.GoOffline(playingNow: false);

        Assert.IsFalse(chooser.BackOnline());
    }

    [TestMethod]
    public void NoSavedSongStarts_TheServerIsToldAtHandBack()
    {
        NextSongChooser chooser = new();
        chooser.GoOffline(playingNow: true);
        chooser.SongEnded();

        // Nothing was saved, so no song starts.
        Assert.AreEqual(NextSongAction.PlaySavedSong, chooser.Next(canTellServer: false));
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true));

        chooser.BackOnline();

        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void GoingOfflineAgain_GivesTheSavedSongsAnotherTry()
    {
        NextSongChooser chooser = new();
        chooser.GoOffline(playingNow: true);
        chooser.SongEnded();
        chooser.Next(canTellServer: false);
        chooser.BackOnline();

        Assert.IsTrue(chooser.GoOffline(playingNow: false), "A song is still waiting, so the kiosk picks.");
        Assert.AreEqual(NextSongAction.PlaySavedSong, chooser.Next(canTellServer: false));
    }

    [TestMethod]
    public void ASongStarting_MeansNothingIsWaiting()
    {
        // The server sent a song before the kiosk could report the last one ending.
        NextSongChooser chooser = new();
        chooser.SongEnded();

        chooser.SongStarted();

        Assert.IsFalse(chooser.SongEndWaiting);
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void StoppingOnPurpose_MeansAFinishedSongDoesNotBringTheMusicBack()
    {
        NextSongChooser chooser = new();
        chooser.SongEnded();

        chooser.StoppedOnPurpose();

        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true));
        Assert.IsFalse(chooser.GoOffline(playingNow: false), "Stopped music stays off when the kiosk goes offline too.");
    }

    [TestMethod]
    public void ASongEndingWhileTheServerIsBeingToldAboutTheLastOne_IsStillReported()
    {
        NextSongChooser chooser = new();

        chooser.SongEnded();
        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));

        // The server's next song arrives and ends before the first report is acknowledged.
        chooser.SongStarted();
        chooser.SongEnded();
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true), "One report at a time.");

        chooser.ServerTold();

        Assert.IsTrue(chooser.SongEndWaiting);
        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void ALateAcknowledgement_DoesNotUndoASongThatStarted()
    {
        NextSongChooser chooser = new();

        chooser.SongEnded();
        chooser.Next(canTellServer: true);
        chooser.SongStarted();
        chooser.ServerTold();

        Assert.IsFalse(chooser.SongEndWaiting);
        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void BetweenSongEnds_IsLongerThanTheServerIgnoresRepeatsFor() =>
        Assert.IsGreaterThan(MusicPlayerService.DuplicateSongEndedWindow, NextSongChooser.BetweenSongEnds);

    // The kiosk waits a moment before telling the server about a very short song, then asks again.
    [TestMethod]
    public void AskingAgainAfterWaiting_TellsTheServer_WhenNothingHasChanged()
    {
        NextSongChooser chooser = WaitingToTellServer();

        chooser.ServerNotTold();

        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void AskingAgainAfterWaiting_DoesNothing_WhenSomebodyChoseASong()
    {
        NextSongChooser chooser = WaitingToTellServer();
        chooser.SomethingChosen();

        chooser.ServerNotTold();

        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: true), "The song they chose would be skipped.");
    }

    [TestMethod]
    public void GoingOffline_BeforeTheChosenSongStarts_PlaysASavedSong()
    {
        NextSongChooser chooser = WaitingToTellServer();
        chooser.SomethingChosen();
        chooser.ServerNotTold();

        Assert.IsTrue(chooser.GoOffline(playingNow: false));
        Assert.AreEqual(NextSongAction.PlaySavedSong, chooser.Next(canTellServer: false));
    }

    [TestMethod]
    public void GoingOffline_BeforeTheChosenSongStarts_WithNoSavedSongs_TellsTheServerOnceItsBack()
    {
        NextSongChooser chooser = WaitingToTellServer();
        chooser.SomethingChosen();
        chooser.ServerNotTold();
        chooser.GoOffline(playingNow: false);
        chooser.Next(canTellServer: false);

        chooser.BackOnline();

        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true), "The music would stay off.");
    }

    [TestMethod]
    public void TheEndOfAChosenSong_IsReportedAsUsual()
    {
        NextSongChooser chooser = new();
        chooser.SongEnded();
        chooser.SomethingChosen();
        chooser.SongStarted();

        chooser.SongEnded();

        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void AskingAgainAfterWaiting_WhenTheConnectionWasLostMeanwhile_TellsTheServerOnceItsBack()
    {
        NextSongChooser chooser = WaitingToTellServer();

        chooser.ServerNotTold();

        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: false));
        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));
    }

    [TestMethod]
    public void AskingAgainAfterWaiting_WhenTheKioskWentOffline_OnlyOneSavedSongFollows()
    {
        NextSongChooser chooser = WaitingToTellServer();
        Assert.IsTrue(chooser.GoOffline(playingNow: false), "A song has ended that the server hasn't heard about.");
        Assert.AreEqual(NextSongAction.PlaySavedSong, chooser.Next(canTellServer: false));

        chooser.ServerNotTold();

        Assert.AreEqual(NextSongAction.Nothing, chooser.Next(canTellServer: false));
    }

    private static NextSongChooser WaitingToTellServer()
    {
        NextSongChooser chooser = new();
        chooser.SongEnded();
        Assert.AreEqual(NextSongAction.TellServer, chooser.Next(canTellServer: true));

        return chooser;
    }
}
