using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Speech;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Speech;

[TestClass]
public class SpeechTemplateTests
{
    [TestMethod]
    public void Keys_FindsEachPartOnce()
    {
        CollectionAssert.AreEqual(
            new[] { "party.child-name", "game.live-time-left" },
            SpeechTemplate.Keys("{party.child-name}, {game.live-time-left} left, {party.child-name}!").ToArray());
        Assert.IsFalse(SpeechTemplate.HasParts("No parts here { at all }"));
    }

    [TestMethod]
    public void Validate_RefusesUnknownParts_AndNeedsAPlainFallbackWhenThereAreParts()
    {
        Assert.IsNull(SpeechTemplate.Validate("Closing in ten minutes.", null));
        Assert.IsNotNull(SpeechTemplate.Validate("Hello {kiosk.secret}", "Hello"));
        Assert.IsNotNull(SpeechTemplate.Validate("{party.child-name}'s party, please come to the arena.", null));
        Assert.IsNotNull(SpeechTemplate.Validate("{party.child-name}'s party", "{party.child-name}"));
        Assert.IsNull(SpeechTemplate.Validate("{party.child-name}'s party", "Can the birthday party please come to the arena."));
    }

    [TestMethod]
    public async Task Fill_PutsEachValueInPlace()
    {
        string? filled = await SpeechTemplate.FillAsync("{game.live-leading-team} lead with {game.live-time-left} to go!",
            key => Task.FromResult<string?>(key == ProjectionBindingKeys.GameLeadingTeam ? "Red team" : "2 minutes"));

        Assert.AreEqual("Red team lead with 2 minutes to go!", filled);
    }

    [TestMethod]
    public async Task Fill_GivesNothing_WhenAnyPartHasNothingToSay_SoTheFallbackIsSpoken()
    {
        string? filled = await SpeechTemplate.FillAsync("{party.child-name}'s party at {party.next-up}",
            key => Task.FromResult(key == ProjectionBindingKeys.PartyChildName ? null : "Laser tag at 14:30"));

        Assert.IsNull(filled);
    }

    [TestMethod]
    public void EveryPart_IsInTheCatalogue_AndHasAnExample()
    {
        Assert.IsTrue(SpeechTemplate.Parts.Count >= 8);

        foreach (ProjectionBindingDescriptor part in SpeechTemplate.Parts)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(SpeechTemplate.ExampleFor(part.Key)), part.Key);
        }
    }
}
