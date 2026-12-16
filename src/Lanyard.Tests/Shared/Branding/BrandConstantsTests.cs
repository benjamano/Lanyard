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
    [DataRow("#fff")]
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
}
