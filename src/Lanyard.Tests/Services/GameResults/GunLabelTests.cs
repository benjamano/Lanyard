using Lanyard.Application.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.GameResults;

[TestClass]
public class GunLabelTests
{
    [TestMethod]
    [DataRow(null, "Gun 7")]
    [DataRow("", "Gun 7")]
    [DataRow("   ", "Gun 7")]
    [DataRow("Viper", "Viper")]
    [DataRow("  Viper ", "Viper")]
    public void AGunIsCalledByItsName_OrItsNumberWhenItHasNone(string? name, string label)
    {
        Assert.AreEqual(label, GunLabel.For(7, name));
    }
}
