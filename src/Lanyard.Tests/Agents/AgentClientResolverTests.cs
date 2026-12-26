using System.Net;
using System.Text;
using Lanyard.Application.Services.Agents;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Agents;

[TestClass]
public class AgentClientResolverTests
{
    private const string Address = "https://app.example/client.json";
    private const string Good = """{"client_id":"https://app.example/client.json","client_name":"App","redirect_uris":["https://app.example/cb"],"token_endpoint_auth_method":"none"}""";

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;

            return Task.FromResult(respond());
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (AgentClientResolver Resolver, StubHandler Handler) Build(Func<HttpResponseMessage> respond)
    {
        StubHandler handler = new(respond);
        Mock<IHttpClientFactory> http = new();
        http.Setup(x => x.CreateClient(AgentClientResolver.HttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false) { MaxResponseContentBufferSize = AgentClientResolver.MaxDocumentBytes });

        return (new AgentClientResolver(Mock.Of<ISystemDbContextFactory>(), http.Object, new MemoryCache(new MemoryCacheOptions()), NullLogger<AgentClientResolver>.Instance), handler);
    }

    [TestMethod]
    public async Task GoodDocument_IsReadAndRemembered()
    {
        (AgentClientResolver resolver, StubHandler handler) = Build(() => Json(Good));

        Result<AgentClientInfo> client = await resolver.ResolveAsync(Address, "lanyard.example");
        await resolver.ResolveAsync(Address, "lanyard.example");

        Assert.AreEqual("App", client.Data!.Name);
        Assert.AreEqual("https://app.example/cb", client.Data.RedirectUris.Single());
        Assert.AreEqual(1, handler.Requests);
    }

    [TestMethod]
    [DataRow("""{"client_id":"https://other.example/client.json","client_name":"App","redirect_uris":["https://app.example/cb"]}""")]
    [DataRow("""{"client_id":"https://app.example/client.json","client_name":"App"}""")]
    [DataRow("""{"client_id":"https://app.example/client.json","redirect_uris":["https://app.example/cb"],"client_secret":"x"}""")]
    [DataRow("""{"client_id":"https://app.example/client.json","redirect_uris":["https://app.example/cb"],"token_endpoint_auth_method":"private_key_jwt"}""")]
    [DataRow("[]")]
    [DataRow("<html>")]
    public async Task BadDocument_IsRefusedAndNotRemembered(string body)
    {
        (AgentClientResolver resolver, StubHandler handler) = Build(() => Json(body));

        Assert.IsFalse((await resolver.ResolveAsync(Address, "lanyard.example")).IsSuccess);
        Assert.IsFalse((await resolver.ResolveAsync(Address, "lanyard.example")).IsSuccess);
        Assert.AreEqual(2, handler.Requests);
    }

    [TestMethod]
    public async Task RedirectErrorOrTooBig_IsRefused()
    {
        Assert.IsFalse((await Build(() => Json(Good, HttpStatusCode.Found)).Resolver.ResolveAsync(Address, "lanyard.example")).IsSuccess);
        Assert.IsFalse((await Build(() => Json(Good, HttpStatusCode.InternalServerError)).Resolver.ResolveAsync(Address, "lanyard.example")).IsSuccess);
        Assert.IsFalse((await Build(() => Json(Good + new string(' ', AgentClientResolver.MaxDocumentBytes))).Resolver.ResolveAsync(Address, "lanyard.example")).IsSuccess);
    }

    // Refused by its address alone, so nothing is fetched.
    [TestMethod]
    [DataRow("http://app.example/client.json")]
    [DataRow("https://app.example/")]
    [DataRow("https://app.example")]
    [DataRow("https://user@app.example/client.json")]
    [DataRow("https://app.example/a/../client.json")]
    [DataRow("https://app.example/client.json#x")]
    [DataRow("https://APP.example/client.json")]
    [DataRow("https://lanyard.example/client.json")]
    [DataRow("file:///etc/passwd")]
    [DataRow("nonsense")]
    [DataRow("")]
    public async Task UnusableAddress_IsNeverFetched(string address)
    {
        (AgentClientResolver resolver, StubHandler handler) = Build(() => Json(Good));

        Assert.IsFalse((await resolver.ResolveAsync(address, "lanyard.example")).IsSuccess);
        Assert.AreEqual(0, handler.Requests);
    }

    // The real handler, against addresses inside the network.
    [TestMethod]
    [DataRow("https://127.0.0.1/client.json")]
    [DataRow("https://169.254.169.254/client.json")]
    [DataRow("https://10.0.0.1/client.json")]
    [DataRow("https://[::1]/client.json")]
    public async Task PrivateAddress_IsNotReached(string address)
    {
        using HttpClient http = new(AgentClientResolver.CreateHandler());

        HttpRequestException refused = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => http.GetAsync(address));
        StringAssert.Contains(refused.Message, "public website");
    }

    [TestMethod]
    public void Name_CantHideOrReorderWhatItSays()
    {
        Assert.AreEqual("Claude live", AgentClientResolver.CleanName(" Claude\u202E\u200B\n live\u0007 \U000E0041", "app.example"));
        Assert.AreEqual("app.example", AgentClientResolver.CleanName("\u200B ", "app.example"));
    }

    // Postgres refuses a longer name, or half an emoji.
    [TestMethod]
    public void Name_IsCutToWhatCanBeStored()
    {
        Assert.AreEqual(new string('a', 99), AgentClientResolver.CleanName(new string('a', 99) + "\U0001F600", "app.example"));
        Assert.AreEqual(100, AgentClientResolver.CleanName(null, new string('a', 200) + ".example").Length);
    }

    [TestMethod]
    [DataRow("https://a.example/cb", "https://a.example/cb", true)]
    [DataRow("https://a.example/cb", "https://a.example:444/cb", false)]
    [DataRow("https://a.example/cb", "https://A.example/cb", false)]
    [DataRow("http://a.example/cb", "http://a.example/cb", false)]
    [DataRow("http://localhost/cb", "http://localhost:3118/cb", true)]
    [DataRow("http://127.0.0.1/cb", "http://127.0.0.1:9/cb", true)]
    [DataRow("http://localhost/cb", "http://127.0.0.1:3118/cb", false)]
    [DataRow("http://localhost/cb", "http://localhost:3118/other", false)]
    [DataRow("http://localhost/cb", "http://localhost:3118/x/../cb", false)]
    [DataRow("http://localhost/cb", "http://localhost:80@evil.example/cb", false)]
    [DataRow("https://localhost/cb", "https://localhost:3118/cb", false)]
    [DataRow("javascript:alert(1)", "javascript:alert(1)", false)]
    [DataRow("app://cb", "app://cb", false)]
    [DataRow("https://a.example/cb#x", "https://a.example/cb#x", false)]
    public void RedirectUri_MatchesExactly_ExceptALoopbackPort(string registered, string requested, bool matches) =>
        Assert.AreEqual(matches, AgentRedirectUri.Matches(registered, requested));
}
