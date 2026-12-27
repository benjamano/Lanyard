using System.Security.Claims;
using Lanyard.App.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

[TestClass]
public class PrerenderHandoffTests
{
    private static ClaimsPrincipal User(string id) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test"));

    [TestMethod]
    public void Take_GivesBackWhatWasLeft_Once()
    {
        PrerenderHandoff handoff = new(new MemoryCache(new MemoryCacheOptions()));
        List<string> data = ["a"];

        string? key = handoff.Leave(User("amy"), data);

        Assert.AreSame(data, handoff.Take<List<string>>(User("amy"), key));
        Assert.IsNull(handoff.Take<List<string>>(User("amy"), key));
    }

    [TestMethod]
    public void Take_RefusesSomeoneElse()
    {
        PrerenderHandoff handoff = new(new MemoryCache(new MemoryCacheOptions()));

        string? key = handoff.Leave(User("amy"), new List<string> { "a" });

        Assert.IsNull(handoff.Take<List<string>>(User("ben"), key));
        Assert.IsNull(handoff.Take<List<string>>(new ClaimsPrincipal(new ClaimsIdentity()), key));
    }

    [TestMethod]
    public void NothingIsLeftForSomeoneSignedOut_AndNoKeyTakesNothing()
    {
        PrerenderHandoff handoff = new(new MemoryCache(new MemoryCacheOptions()));

        Assert.IsNull(handoff.Leave(new ClaimsPrincipal(new ClaimsIdentity()), new List<string>()));
        Assert.IsNull(handoff.Take<List<string>>(User("amy"), null));
        Assert.IsNull(handoff.Take<List<string>>(User("amy"), "unknown"));
    }
}
