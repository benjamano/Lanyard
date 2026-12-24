using System.Xml.Linq;
using Lanyard.App.Components.Seasonal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// The Christmas drawings are put together from strings, so nothing else would notice a broken one.
[TestClass]
public class SeasonalArtTests
{
    [TestMethod]
    public void EveryDrawing_IsWellFormed()
    {
        (string Name, string Svg)[] drawings =
        [
            (nameof(SeasonalArt.HeroTrees), SeasonalArt.HeroTrees.Value),
            (nameof(SeasonalArt.HeroSnow), SeasonalArt.HeroSnow.Value),
            (nameof(SeasonalArt.HeroFlakes), SeasonalArt.HeroFlakes.Value),
            (nameof(SeasonalArt.MenuTrees), SeasonalArt.MenuTrees.Value),
            (nameof(SeasonalArt.MenuTreesBare), SeasonalArt.MenuTreesBare.Value),
            (nameof(SeasonalArt.Forest), SeasonalArt.Forest.Value),
            (nameof(SeasonalArt.Robin), SeasonalArt.Robin.Value),
            (nameof(SeasonalArt.Holly), SeasonalArt.Holly.Value)
        ];

        foreach ((string name, string svg) in drawings)
        {
            XElement drawing = XElement.Parse($"<svg>{svg}</svg>");

            Assert.IsTrue(drawing.Descendants().Any(), $"{name} is empty.");
            Assert.IsFalse(svg.Contains("NaN", StringComparison.Ordinal), $"{name} has a number that isn't one.");
        }
    }

    // Behind a company name long enough to reach the last tree, white text would run over its snow.
    [TestMethod]
    public void MenuTreesBare_HasNoSnowOnItsTrees()
    {
        const string snowOnATree = "opacity=\".92\"";

        Assert.IsTrue(SeasonalArt.MenuTrees.Value.Contains(snowOnATree, StringComparison.Ordinal));
        Assert.IsFalse(SeasonalArt.MenuTreesBare.Value.Contains(snowOnATree, StringComparison.Ordinal));
    }

    // js/seasonalThemes.js finds these by class to move them, and fails without them.
    [TestMethod]
    [DataRow("robin-legs")]
    [DataRow("robin-tail")]
    [DataRow("robin-wing")]
    [DataRow("robin-eye")]
    public void Robin_HasThePartsTheScriptMoves(string part)
    {
        Assert.IsTrue(SeasonalArt.Robin.Value.Contains($"class=\"{part}\"", StringComparison.Ordinal));
    }
}
