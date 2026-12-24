using Lanyard.Application.Services.Authentication;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Authentication;

[TestClass]
public class SignInRetryCookieTests
{
    [TestMethod]
    public void Parse_ReadsBackWhatEncodeWrote()
    {
        SignInRetryCookie.Retry? retry = SignInRetryCookie.Parse(SignInRetryCookie.Encode(" sam@example.com ", 12));

        Assert.IsNotNull(retry);
        Assert.AreEqual("sam@example.com", retry.Username);
        Assert.AreEqual(12, retry.LocationId);
    }

    [TestMethod]
    public void Parse_KeepsAUsernameThatContainsABar()
    {
        SignInRetryCookie.Retry? retry = SignInRetryCookie.Parse(SignInRetryCookie.Encode("odd|name", null));

        Assert.IsNotNull(retry);
        Assert.AreEqual("odd|name", retry.Username);
        Assert.IsNull(retry.LocationId);
    }

    [TestMethod]
    public void Parse_LocationWithoutAUsername_KeepsTheLocation()
    {
        SignInRetryCookie.Retry? retry = SignInRetryCookie.Parse(SignInRetryCookie.Encode(null, 3));

        Assert.IsNotNull(retry);
        Assert.IsNull(retry.Username);
        Assert.AreEqual(3, retry.LocationId);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("no-bar-here")]
    [DataRow("|")]
    [DataRow("abc|")]
    public void Parse_NothingUsable_ReturnsNull(string? value)
    {
        Assert.IsNull(SignInRetryCookie.Parse(value));
    }

    [TestMethod]
    public void Encode_DropsAnOverlongUsername()
    {
        SignInRetryCookie.Retry? retry = SignInRetryCookie.Parse(SignInRetryCookie.Encode(new string('a', 300), 4));

        Assert.IsNotNull(retry);
        Assert.IsNull(retry.Username);
        Assert.AreEqual(4, retry.LocationId);
    }
}
