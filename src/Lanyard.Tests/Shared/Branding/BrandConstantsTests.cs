using Lanyard.Infrastructure.Branding;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Branding;

[TestClass]
public class BrandConstantsTests
{
    [TestMethod]
    [DataRow("#3b45b5")] // Lanyard indigo
    [DataRow("#C32C28")] // Play2Day red
    [DataRow("#000000")]
    public void ReadableTextOn_DarkColour_IsWhite(string colour)
    {
        Assert.AreEqual("#ffffff", BrandConstants.ReadableTextOn(colour));
    }

    [TestMethod]
    [DataRow("#ffffff")]
    [DataRow("#f5d90a")] // bright yellow
    [DataRow("#9be7c4")] // mint
    public void ReadableTextOn_PaleColour_IsDark(string colour)
    {
        Assert.AreEqual(BrandConstants.DarkTextOnColourHex, BrandConstants.ReadableTextOn(colour));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("red")]
    [DataRow("#ff")]
    public void ReadableTextOn_UnreadableValue_FallsBackToWhite(string? colour)
    {
        Assert.AreEqual("#ffffff", BrandConstants.ReadableTextOn(colour));
    }

    [TestMethod]
    public void RelativeLuminance_EndsOfTheScale()
    {
        Assert.AreEqual(0.0, BrandConstants.RelativeLuminance("#000000")!.Value, 0.0001);
        Assert.AreEqual(1.0, BrandConstants.RelativeLuminance("ffffff")!.Value, 0.0001);
    }

    [TestMethod]
    [DataRow("#ffffff", true)]
    [DataRow("#f5d90a", true)]
    [DataRow("#9be7c4", true)]
    [DataRow("#3b45b5", false)]
    [DataRow("#C32C28", false)]
    [DataRow("#767676", false)] // 4.5:1, plenty
    [DataRow("#ff0", true)] // short form
    [DataRow("", false)]
    [DataRow(null, false)]
    public void IsTooPaleForWhiteText(string? colour, bool expected)
    {
        Assert.AreEqual(expected, BrandConstants.IsTooPaleForWhiteText(colour));
    }

    [TestMethod]
    [DataRow("Play2Day", "P2D")]
    [DataRow("Starlight Leisure", "SL")]
    [DataRow("Big Fun Arena Ltd", "BFA")]
    [DataRow("acme", "AC")]
    [DataRow("  ", "?")]
    [DataRow(null, "?")]
    [DataRow("🎉 Party Co", "PC")]
    public void CompanyInitials(string? name, string expected)
    {
        Assert.AreEqual(expected, BrandConstants.CompanyInitials(name));
    }

    [TestMethod]
    [DataRow("#C32C28", "#C32C28")]
    [DataRow(" #abc ", "#abc")]
    [DataRow(null, BrandConstants.PrimaryColorHex)]
    [DataRow("", BrandConstants.PrimaryColorHex)]
    [DataRow("red;background-image:url(x)", BrandConstants.PrimaryColorHex)]
    [DataRow("#12345", BrandConstants.PrimaryColorHex)]
    public void ResolveAccentColor_OnlyPassesHexColours(string? stored, string expected)
    {
        Assert.AreEqual(expected, BrandConstants.ResolveAccentColor(stored));
    }
}
