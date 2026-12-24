using System.Net;
using System.Text.Json;
using Lanyard.Application.Services.Email;
using Lanyard.Infrastructure.Branding;
using Lanyard.Infrastructure.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Email;

// The badge look every email is sent in.
[TestClass]
public class EmailLayoutTests
{
    [TestMethod]
    public void Page_PutsTheCompanyColourOnTheBand_AndEncodesTheTitle()
    {
        string html = EmailLayout.Page("Tom & Jerry's <shifts>", "<p>Body</p>", "https://x.example/logo?a=1&b=2", "#C32C28", "https://x.example/icon-192.png");

        StringAssert.Contains(html, "background: #C32C28");
        StringAssert.Contains(html, "Tom &amp; Jerry&#39;s &lt;shifts&gt;");
        StringAssert.Contains(html, "https://x.example/logo?a=1&amp;b=2");
        StringAssert.Contains(html, "https://x.example/icon-192.png");
        StringAssert.Contains(html, "Sent with Lanyard");
        StringAssert.Contains(html, "<p>Body</p>");
    }

    [TestMethod]
    public void Page_WithoutALogoOrIcon_LeavesBothOut()
    {
        string html = EmailLayout.Page("Title", "<p>Body</p>", null, "#C32C28", null);

        Assert.IsFalse(html.Contains("<img"), "no image without a URL for it");
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("red; background: url(x)")]
    [DataRow("#12345")]
    public void Page_AnythingButAHexColour_FallsBackToLanyardsOwn(string? accent)
    {
        string html = EmailLayout.Page("Title", "", null, accent, null);

        StringAssert.Contains(html, $"background: {BrandConstants.PrimaryColorHex}");
        Assert.IsFalse(html.Contains("url(x)"));
    }

    [TestMethod]
    public void Button_OnAPaleColour_UsesDarkText()
    {
        string html = EmailLayout.Button("https://x.example/a", "Go", "#F5D90A");

        StringAssert.Contains(html, $"color: {BrandConstants.DarkTextOnColourHex}");
    }

    [TestMethod]
    public void Button_OnADarkColour_UsesWhiteText_AndEncodesTheLink()
    {
        string html = EmailLayout.Button("https://x.example/a?x=1&y=2", "Set <your> password", "#3b45b5");

        StringAssert.Contains(html, "color: #ffffff");
        StringAssert.Contains(html, "https://x.example/a?x=1&amp;y=2");
        StringAssert.Contains(html, "Set &lt;your&gt; password");
        StringAssert.Contains(html, "Or open: <a href=\"https://x.example/a?x=1&amp;y=2\"");
    }

    [TestMethod]
    public void Button_WithARelativeLink_LeavesTheAddressOut()
    {
        Assert.IsFalse(EmailLayout.Button("/rota", "Open rota", "#3b45b5").Contains("Or open:"));
    }

    [TestMethod]
    public async Task Emails_WithAPublicAddress_SignOffWithTheLambdaIcon()
    {
        CapturingHandler handler = new();
        EmailService service = new(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.resend.com/") },
            Options.Create(new EmailOptions { ResendApiKey = "k", FromAddress = "noreply@example.com", FromName = "Lanyard", PublicBaseUrl = "https://lanyard.example/" }),
            NullLogger<EmailService>.Instance);

        await service.SendTrainingDueSoonEmailAsync(new UserProfile { Id = "u", Email = "u@example.com", FirstName = "Jane" },
            "Fire Safety", new DateTime(2026, 9, 2), "https://lanyard.example/training", null, "#C32C28");

        string html = JsonDocument.Parse(handler.Body!).RootElement.GetProperty("html").GetString()!;
        StringAssert.Contains(html, "https://lanyard.example/icon-192.png");
        StringAssert.Contains(html, "https://lanyard.example/logo.png");
        StringAssert.Contains(html, "Training due soon");
        StringAssert.Contains(html, "Open training");
    }

    [TestMethod]
    public async Task Emails_WithNoPublicAddress_AndARelativeLink_LeaveTheImagesOut()
    {
        CapturingHandler handler = new();
        EmailService service = new(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.resend.com/") },
            Options.Create(new EmailOptions { ResendApiKey = "k", FromAddress = "noreply@example.com", FromName = "Lanyard", PublicBaseUrl = "" }),
            NullLogger<EmailService>.Instance);

        await service.SendNoticeEmailAsync(new UserProfile { Id = "u", Email = "u@example.com", FirstName = "Jane" },
            "Something happened", ["A line"], "Open it", "/rota", null, "#C32C28");

        string html = JsonDocument.Parse(handler.Body!).RootElement.GetProperty("html").GetString()!;
        Assert.IsFalse(html.Contains("file:"), "a relative link must not become a file: origin");
        Assert.IsFalse(html.Contains("<img"), "no images without a public address");
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
