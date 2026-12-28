using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared;

[TestClass]
public class KioskExitNoteTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"lanyard-exit-{Guid.NewGuid():N}");

    private string NotePath => Path.Combine(_folder, "last-exit.txt");

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    [TestMethod]
    public void EachRun_SaysHowTheOneBeforeItEnded()
    {
        Assert.IsNull(new KioskExitNote(NotePath).Begin(), "The first run ever has nothing to go on.");

        KioskExitNote killed = new(NotePath);
        Assert.AreEqual(KioskLastExit.Unexpected, killed.Begin(), "The run before left no reason.");

        // Updating ends in an ordinary close, which mustn't hide why.
        killed.Leave(KioskLastExit.Update);
        killed.Leave(KioskLastExit.Closed);
        Assert.AreEqual(KioskLastExit.Update, new KioskExitNote(NotePath).Begin());
    }

    [TestMethod]
    public void AnUpdateThatFailed_DoesntHideALaterCrash()
    {
        KioskExitNote note = new(NotePath);
        note.Begin();
        note.Leave(KioskLastExit.Update);
        note.StayedOpen();
        Assert.AreEqual(KioskLastExit.Unexpected, new KioskExitNote(NotePath).Begin(), "Killed later on.");

        note = new KioskExitNote(NotePath);
        note.Begin();
        note.Leave(KioskLastExit.Requested);
        note.Crashed();
        Assert.AreEqual(KioskLastExit.Unexpected, new KioskExitNote(NotePath).Begin());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("nonsense")]
    [DataRow("99")]
    public void ANoteThatMakesNoSense_IsNotGuessedAt(string text)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(NotePath, text);

        Assert.IsNull(new KioskExitNote(NotePath).Begin());
    }

    [TestMethod]
    public void ADiskThatCantBeWritten_IsNeverAProblem()
    {
        // A folder where the file should be.
        Directory.CreateDirectory(NotePath);
        KioskExitNote note = new(NotePath);

        Assert.IsNull(note.Begin());
        note.Leave(KioskLastExit.Requested);
    }
}
