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

    private static Task<Lanyard.Infrastructure.DTO.Result<IReadOnlyList<ExternalBookingDto>>> Fetch(JustStepClient client, bool withEmails = false)
        => client.FetchBookingsAsync(new JustStepVisit("user@example.com", "pw"), new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), withEmails);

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

    private static JustStepClient GetClientWithReport(string report) => GetClient(request => request.RequestUri!.AbsolutePath switch
    {
        "/admin/login" when request.Method == HttpMethod.Get => Html(LoginPage),
        "/admin/login" => Redirect("https://juststeponline.com/admin"),
        "/admin/booking-reports" => Html("<script>var TOKEN = 'report-token';</script>"),
        _ => Html(report)
    });

    private const string OneBooking = """
        <table>
          <tr><th>Party Ref</th><th>Party Time</th><th>Contact</th><th>Tel No</th><th>Child Name</th><th>Party Type / Comments</th><th>No.Of children</th><th>Total Due</th><th>Discount</th><th>Paid</th><th>Balance Due</th><th>Book Type</th></tr>
          <tr><td colspan="12">Friday 04-12-2026</td></tr>
          <tr><td>101</td><td>10:30AM - 12:30PM</td><td>Alex Carter</td><td>07700900001</td><td>Robin Carter,2020-12-04,</td><td>Play Party</td><td>10</td><td>180.00</td><td>0.00</td><td>50.00</td><td>130.00</td><td>Confirmed</td></tr>
          <tr><td colspan="6">Totals for Friday 04-12-2026</td><td>10</td><td>0.00</td><td>50</td><td>130</td><td></td></tr>
        </table>
        """;

    [TestMethod]
    public async Task Fetch_ReportAsExpected_ReturnsItsBookings()
    {
        var result = await Fetch(GetClientWithReport(OneBooking));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual("101", result.Data!.Single().Ref);
    }

    private sealed class DroppedConnection : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("The response ended prematurely.");
    }

    // Answers the ordinary report, then drops the connection partway through the one with the emails.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Fetch_ConnectionDropsPartwayThrough_OnlyFailsForTheReportItself(bool onEmails)
    {
        int reports = 0;
        JustStepClient client = GetClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/admin/login" when request.Method == HttpMethod.Get => Html(LoginPage),
            "/admin/login" => Redirect("https://juststeponline.com/admin"),
            "/admin/booking-reports" => Html("<script>var TOKEN = 'report-token';</script>"),
            _ => ++reports == (onEmails ? 2 : 1) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DroppedConnection()) } : Html(OneBooking)
        });

        var result = await Fetch(client, withEmails: true);

        Assert.AreEqual(onEmails, result.IsSuccess, result.Error);

        if (onEmails)
        {
            Assert.AreEqual("101", result.Data!.Single().Ref);
        }
        else
        {
            Assert.AreEqual("Couldn't reach Just Step Online. Check the connection and try again.", result.Error);
        }
    }

    [TestMethod]
    public async Task Fetch_ReportWithoutThePartyTable_Fails()
    {
        var result = await Fetch(GetClientWithReport("<h1>Our new reports</h1>"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(JustStepClient.ReportChangedMessage, result.Error);
    }

    // Bookings past the cut-off would look like they had been removed from Just Step, and be cancelled.
    [TestMethod]
    public async Task Fetch_ReportOverTheSizeLimit_FailsRatherThanReadingPartOfIt()
    {
        var result = await Fetch(GetClientWithReport(OneBooking + new string(' ', JustStepClient.MaxResponseBytes)));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(JustStepClient.PageTooLongMessage, result.Error);
    }

    [TestMethod]
    public async Task TestLogin_SignInPageOverTheSizeLimit_Fails()
    {
        var result = await GetClient(_ => Html(new string(' ', JustStepClient.MaxResponseBytes + 1))).TestLoginAsync("user@example.com", "pw");

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task Fetch_ReportExactlyAtTheSizeLimit_IsRead()
    {
        var result = await Fetch(GetClientWithReport(OneBooking + new string(' ', JustStepClient.MaxResponseBytes - OneBooking.Length)));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(1, result.Data!.Count);
    }
}
