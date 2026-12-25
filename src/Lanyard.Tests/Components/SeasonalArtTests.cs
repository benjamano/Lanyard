using System.Xml.Linq;
using Lanyard.App.Components.Seasonal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// The Christmas and New Year drawings are put together from strings, so nothing else would notice a broken one.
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
            (nameof(SeasonalArt.Holly), SeasonalArt.Holly.Value),
            (nameof(NewYearArt.HeroTown), NewYearArt.HeroTown.Value),
            (nameof(NewYearArt.Street), NewYearArt.Street.Value),
            (nameof(NewYearArt.MenuTown), NewYearArt.MenuTown.Value),
            (nameof(NewYearArt.MenuTownDark), NewYearArt.MenuTownDark.Value),
            (nameof(NewYearArt.Town), NewYearArt.Town.Value),
            (nameof(NewYearArt.Popper), NewYearArt.Popper.Value)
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

    [TestMethod]
    public void MenuTownDark_HasNothingLit()
    {
        Assert.IsTrue(NewYearArt.MenuTown.Value.Contains("season-lit", StringComparison.Ordinal));
        Assert.IsFalse(NewYearArt.MenuTownDark.Value.Contains("season-lit", StringComparison.Ordinal));
    }

    // The hours are written along the bottom of the day board, over the lowest 38 of its 190 units.
    [TestMethod]
    public void HeroTown_HasNoWindowBehindTheHours()
    {
        double[] windows = XElement.Parse($"<svg>{NewYearArt.HeroTown.Value}</svg>").Descendants("rect")
            .Select(x => double.Parse(x.Attribute("y")!.Value, System.Globalization.CultureInfo.InvariantCulture)
                + double.Parse(x.Attribute("height")!.Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();

        Assert.AreNotEqual(0, windows.Length);
        Assert.IsTrue(windows.All(bottom => bottom < 190 - 38), "A window reaches down behind the hours.");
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
