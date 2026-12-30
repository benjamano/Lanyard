using Lanyard.App.Services.Undo;

namespace Lanyard.Tests.Components;

[TestClass]
public class UndoMessageTests
{
    [TestMethod]
    public void Shorten_LeavesAShortNameAlone()
    {
        Assert.AreEqual("Deleted “Fire drill”", UndoMessage.Shorten("Deleted “Fire drill”"));
    }

    [TestMethod]
    public void Shorten_CutsALongNameInsideItsQuotes()
    {
        string shortened = UndoMessage.Shorten($"Removed “{new string('a', 120)}” from “Opening checks”");

        Assert.AreEqual($"Removed “{new string('a', 40)}…” from “Opening checks”", shortened);
    }

    [TestMethod]
    public void Shorten_DoesNotSplitAnEmoji()
    {
        string shortened = UndoMessage.Shorten($"Deleted “{new string('a', 39)}\U0001F389 party”");

        Assert.AreEqual($"Deleted “{new string('a', 39)}…”", shortened);
    }
}
