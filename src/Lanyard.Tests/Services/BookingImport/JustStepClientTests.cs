using System.Net;
using Lanyard.Application.Services.BookingImport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.BookingImport;

[TestClass]
public class JustStepClientTests
{
    private const string LoginPage = """<form><input type="hidden" name="_token" value="form-token"></form>""";

    // Plays a fake Just Step Online: answers each request by path, after the real client's
    // hand-managed redirects (the client never follows them itself).
    private sealed class FakeJustStep(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private static JustStepClient GetClient(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        Mock<IHttpClientFactory> factory = new();
        factory.Setup(f => f.CreateClient(JustStepClient.HttpClientName))
            .Returns(() => new HttpClient(new FakeJustStep(respond)));
        return new JustStepClient(factory.Object, NullLogger<JustStepClient>.Instance);
    }

    private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage Redirect(string location)
    {
        HttpResponseMessage response = new(HttpStatusCode.Found) { Content = new StringContent(string.Empty) };
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static Task<Lanyard.Infrastructure.DTO.Result<IReadOnlyList<ExternalBookingDto>>> Fetch(JustStepClient client)
        => client.FetchBookingsAsync("user@example.com", "pw", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));

    [TestMethod]
    public void IsEmailVerificationGate_SpotsRedirectOrPageWording()
    {
        Assert.IsTrue(JustStepClient.IsEmailVerificationGate("https://juststeponline.com/admin/verify-email", string.Empty));
        Assert.IsTrue(JustStepClient.IsEmailVerificationGate(null, "<h1>Verify your email address</h1>"));
        Assert.IsFalse(JustStepClient.IsEmailVerificationGate("https://juststeponline.com/admin", "<h1>Dashboard</h1>"));
        Assert.IsFalse(JustStepClient.IsEmailVerificationGate(null, string.Empty));
        Assert.IsTrue(JustStepClient.IsEmailVerificationGate("https://juststeponline.com/email/verify", string.Empty));
        Assert.IsFalse(JustStepClient.IsEmailVerificationGate("https://juststeponline.com/admin/verify-code", "<h1>Enter your code</h1>"));
    }

    [TestMethod]
    public async Task Fetch_ReportPageRedirectsToVerifyEmail_ReturnsVerificationMessage()
    {
        JustStepClient client = GetClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/admin/login" when request.Method == HttpMethod.Get => Html(LoginPage),
            "/admin/login" => Redirect("https://juststeponline.com/admin"),
            "/admin/booking-reports" => Redirect("https://juststeponline.com/admin/verify-email"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var result = await Fetch(client);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(JustStepClient.EmailVerificationMessage, result.Error);
    }

    [TestMethod]
    public async Task Fetch_ReportPageShowsVerifyEmailPage_ReturnsVerificationMessage()
    {
        JustStepClient client = GetClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/admin/login" when request.Method == HttpMethod.Get => Html(LoginPage),
            "/admin/login" => Redirect("https://juststeponline.com/admin"),
            "/admin/booking-reports" => Html("""
                <meta name="csrf-token" content="page-token">
                <div>Please verify your email to carry on using JustStepOnline.</div><h1>Verify your email address</h1>
                <form><input type="hidden" name="_token" value="page-token"><button>Send me a confirmation link</button></form>
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var result = await Fetch(client);

        Assert.AreEqual(JustStepClient.EmailVerificationMessage, result.Error);
    }

    [TestMethod]
    public async Task Login_RedirectsToVerifyEmail_TestConnectionSaysSo()
    {
        JustStepClient client = GetClient(request => request.Method == HttpMethod.Get
            ? Html(LoginPage)
            : Redirect("https://juststeponline.com/admin/email/verify"));

        var result = await client.TestLoginAsync("user@example.com", "pw");

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(JustStepClient.EmailVerificationMessage, result.Error);
    }

    [TestMethod]
    public async Task Fetch_ReportDataReturnsVerifyPageWith200_ReturnsVerificationMessage()
    {
        JustStepClient client = GetClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/admin/login" when request.Method == HttpMethod.Get => Html(LoginPage),
            "/admin/login" => Redirect("https://juststeponline.com/admin"),
            "/admin/booking-reports" => Html("<script>var TOKEN = 'report-token';</script>"),
            _ => Html("<h1>Verify your email address</h1>")
        });

        var result = await Fetch(client);

        Assert.AreEqual(JustStepClient.EmailVerificationMessage, result.Error);
    }

    [TestMethod]
    public async Task Login_BouncedBackToLogin_IsRejected()
    {
        JustStepClient client = GetClient(request => request.Method == HttpMethod.Get
            ? Html(LoginPage)
            : Redirect("https://juststeponline.com/admin/login"));

        var result = await Fetch(client);

        Assert.AreEqual(JustStepClient.RejectedSignInMessage, result.Error);
    }

    [TestMethod]
    public async Task Fetch_ReportPageUnrecognised_StillReportsChangedPage()
    {
        JustStepClient client = GetClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/admin/login" when request.Method == HttpMethod.Get => Html(LoginPage),
            "/admin/login" => Redirect("https://juststeponline.com/admin"),
            _ => Html("<h1>Something new</h1>")
        });

        var result = await Fetch(client);

        Assert.AreEqual("Signed in, but Just Step Online's report page looked different than expected.", result.Error);
    }
}
