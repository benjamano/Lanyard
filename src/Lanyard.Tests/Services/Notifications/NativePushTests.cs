using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lanyard.Application.Services.Notifications;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Lib.Net.Http.WebPush;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Notifications;

// The iPhone and Android apps' notifications: their tokens live with the browsers' subscriptions as
// "fcm:"/"apns:" endpoints, go through INativePushClient, and follow the same keep/remove rules.
[TestClass]
public class NativePushTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string FcmToken = "dQw4w9WgXcQ:APA91b" + new string('x', 140);
    private static readonly string ApnsToken = new('a', 64);

    private static PushContent Content => new("You're working tomorrow", "09:00–17:00 at Ipswich", "/rota", "shift-reminder-20261202",
        PushMessageUrgency.High, TimeSpan.FromHours(12));

    // ---- endpoints

    [TestMethod]
    public void Endpoint_ParsesBothPlatforms_AndRejectsJunk()
    {
        Assert.IsTrue(NativePushEndpoint.TryParse("fcm:" + FcmToken, out NativePushPlatform fcm, out string fcmToken));
        Assert.AreEqual(NativePushPlatform.Fcm, fcm);
        Assert.AreEqual(FcmToken, fcmToken);

        Assert.IsTrue(NativePushEndpoint.TryParse("apns:" + ApnsToken, out NativePushPlatform apns, out _));
        Assert.AreEqual(NativePushPlatform.Apns, apns);

        Assert.IsFalse(NativePushEndpoint.IsNative("https://fcm.googleapis.com/fcm/send/abc"));
        Assert.IsFalse(NativePushEndpoint.IsNative("fcm:short"));
        Assert.IsFalse(NativePushEndpoint.IsNative("apns:" + new string('z', 64)), "APNs tokens are hex");
        Assert.IsFalse(NativePushEndpoint.IsNative("fcm:" + FcmToken + "/../x"));
        Assert.IsFalse(NativePushEndpoint.IsNative(null));
    }

    [TestMethod]
    public async Task Subscription_AppToken_IsSaved_AndLabelledAsTheApp()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        PushSubscriptionService service = new(SchedulingTestHelpers.GetFactory(options), new TestClock(Now), NullLogger<PushSubscriptionService>.Instance);
        const string appUserAgent = "Mozilla/5.0 (Linux; Android 16; Pixel 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Mobile Safari/537.36 LanyardApp";

        Result<bool> saved = await service.SaveAsync("amy", new PushSubscriptionInput("fcm:" + FcmToken, "native", "native"), new DeviceReport(appUserAgent, 5, true));
        Result<bool> junk = await service.SaveAsync("amy", new PushSubscriptionInput("fcm:nope", "native", "native"), new DeviceReport(appUserAgent, 5, true));

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        Assert.IsFalse(junk.IsSuccess);
        await using ApplicationDbContext ctx = new(options);
        Assert.AreEqual("Lanyard app on Android", (await ctx.PushSubscriptions.SingleAsync()).DeviceLabel);
    }

    [TestMethod]
    public async Task Subscription_NewAppToken_ReplacesTheOldRow_OnlyTheirOwn()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        PushSubscriptionService service = new(SchedulingTestHelpers.GetFactory(options), new TestClock(Now), NullLogger<PushSubscriptionService>.Instance);
        DeviceReport app = new("Mozilla/5.0 (Linux; Android 16) LanyardApp", 5, true);
        string oldEndpoint = "fcm:" + FcmToken;
        string newEndpoint = "fcm:" + FcmToken.Replace('x', 'y');

        await service.SaveAsync("amy", new PushSubscriptionInput(oldEndpoint, "native", "native"), app);
        await service.SaveAsync("sam", new PushSubscriptionInput("fcm:" + FcmToken.Replace('x', 'z'), "native", "native"), app);
        await service.SaveAsync("amy", new PushSubscriptionInput(newEndpoint, "native", "native", Replaces: oldEndpoint), app);
        // Someone else's endpoint named as "replaced" is ignored.
        await service.SaveAsync("amy", new PushSubscriptionInput(newEndpoint, "native", "native", Replaces: "fcm:" + FcmToken.Replace('x', 'z')), app);

        await using ApplicationDbContext ctx = new(options);
        List<string> endpoints = await ctx.PushSubscriptions.OrderBy(x => x.UserId).Select(x => x.UserId + " " + x.Endpoint).ToListAsync();
        CollectionAssert.AreEqual(new[] { "amy " + newEndpoint, "sam fcm:" + FcmToken.Replace('x', 'z') }, endpoints);
    }

    [TestMethod]
    public void AvailableFor_UsesTheAppsPlatformKeys_OrTheBrowsersVapidKeys()
    {
        Mock<INativePushClient> native = new();
        native.Setup(x => x.IsConfigured(NativePushPlatform.Fcm)).Returns(true);
        native.Setup(x => x.IsConfigured(NativePushPlatform.Apns)).Returns(false);
        WebPushSender sender = new(SchedulingTestHelpers.GetFactory(SchedulingTestHelpers.GetInMemoryOptions()), Mock.Of<IHttpClientFactory>(),
            VapidKeys.Create(new PushOptions(), null, false, NullLogger.Instance), new TestClock(Now), NullLogger<WebPushSender>.Instance, native.Object);

        Assert.IsTrue(sender.IsAvailableFor(new DeviceReport("Mozilla/5.0 (Linux; Android 16) LanyardApp", 5, true)));
        Assert.IsFalse(sender.IsAvailableFor(new DeviceReport("Mozilla/5.0 (iPhone; CPU iPhone OS 19_0 like Mac OS X) LanyardApp", 5, true)));
        Assert.IsFalse(sender.IsAvailableFor(new DeviceReport("Mozilla/5.0 (Windows NT 10.0) Chrome/140.0", 0, false)), "no VAPID keys");
    }

    // ---- the sender's routing and bookkeeping

    private static async Task SeedAsync(DbContextOptions<ApplicationDbContext> options, string endpoint, int failures = 0)
    {
        await using ApplicationDbContext ctx = new(options);
        ctx.PushSubscriptions.Add(new UserPushSubscription
        {
            UserId = "amy",
            Endpoint = endpoint,
            P256dh = NativePushEndpoint.NativeKeyPlaceholder,
            Auth = NativePushEndpoint.NativeKeyPlaceholder,
            DeviceLabel = "Lanyard app on Android",
            CreatedUtc = Now.AddDays(-1),
            LastSeenUtc = Now.AddDays(-1),
            ConsecutiveFailures = failures
        });
        await ctx.SaveChangesAsync();
    }

    private static WebPushSender Sender(DbContextOptions<ApplicationDbContext> options, INativePushClient native) =>
        // No VAPID keys: only the apps can be pushed to, which must still work.
        new(SchedulingTestHelpers.GetFactory(options), Mock.Of<IHttpClientFactory>(),
            VapidKeys.Create(new PushOptions(), null, false, NullLogger.Instance), new TestClock(Now), NullLogger<WebPushSender>.Instance, native);

    private static Mock<INativePushClient> Native(NativePushResult result, bool configured = true)
    {
        Mock<INativePushClient> native = new();
        native.Setup(x => x.IsAnyConfigured).Returns(configured);
        native.Setup(x => x.IsConfigured(It.IsAny<NativePushPlatform>())).Returns(configured);
        native.Setup(x => x.SendAsync(It.IsAny<NativePushPlatform>(), It.IsAny<string>(), It.IsAny<PushContent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return native;
    }

    private static async Task<UserPushSubscription?> DeviceAsync(DbContextOptions<ApplicationDbContext> options)
    {
        await using ApplicationDbContext ctx = new(options);
        return await ctx.PushSubscriptions.SingleOrDefaultAsync();
    }

    [TestMethod]
    public async Task Send_AppDevice_GoesThroughTheNativeClient_WithItsToken()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        await SeedAsync(options, "fcm:" + FcmToken, failures: 2);
        Mock<INativePushClient> native = Native(NativePushResult.Delivered);

        PushSendSummary summary = await Sender(options, native.Object).SendToUserAsync("amy", Content);

        Assert.AreEqual(1, summary.Delivered);
        native.Verify(x => x.SendAsync(NativePushPlatform.Fcm, FcmToken, It.IsAny<PushContent>(), It.IsAny<CancellationToken>()), Times.Once);
        UserPushSubscription device = (await DeviceAsync(options))!;
        Assert.AreEqual(0, device.ConsecutiveFailures);
        Assert.AreEqual(Now, device.LastSuccessUtc);
    }

    [TestMethod]
    public async Task Send_AppUninstalled_RemovesTheDevice()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        await SeedAsync(options, "apns:" + ApnsToken);

        PushSendSummary summary = await Sender(options, Native(NativePushResult.Gone).Object).SendToUserAsync("amy", Content);

        Assert.AreEqual(1, summary.Removed);
        Assert.IsNull(await DeviceAsync(options));
    }

    [TestMethod]
    public async Task Send_RejectedByTheService_KeepsTheDevice_WithoutCountingAFailure()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        await SeedAsync(options, "fcm:" + FcmToken, failures: 4);

        await Sender(options, Native(NativePushResult.Rejected).Object).SendToUserAsync("amy", Content);

        Assert.AreEqual(4, (await DeviceAsync(options))!.ConsecutiveFailures);
    }

    [TestMethod]
    public async Task Send_FifthFailureInARow_RemovesTheDevice()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        await SeedAsync(options, "fcm:" + FcmToken, failures: WebPushSender.MaxConsecutiveFailures - 1);

        await Sender(options, Native(NativePushResult.Failed).Object).SendToUserAsync("amy", Content);

        Assert.IsNull(await DeviceAsync(options));
    }

    [TestMethod]
    public async Task Send_PlatformWithoutKeys_LeavesTheDeviceAlone()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        await SeedAsync(options, "apns:" + ApnsToken, failures: 4);
        Mock<INativePushClient> native = Native(NativePushResult.Failed);
        native.Setup(x => x.IsConfigured(NativePushPlatform.Apns)).Returns(false);

        PushSendSummary summary = await Sender(options, native.Object).SendToUserAsync("amy", Content);

        Assert.AreEqual(0, summary.Delivered);
        Assert.AreEqual(4, (await DeviceAsync(options))!.ConsecutiveFailures);
        native.Verify(x => x.SendAsync(It.IsAny<NativePushPlatform>(), It.IsAny<string>(), It.IsAny<PushContent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- the Firebase and Apple requests

    private sealed class FakeService(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request, body));
            return answer(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (NativePushClient Client, FakeService Service) Client(NativePushOptions options, Func<HttpRequestMessage, string, HttpResponseMessage> answer)
    {
        FakeService service = new(answer);
        Mock<IHttpClientFactory> clients = new();
        clients.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(service, disposeHandler: false));
        return (new NativePushClient(Options.Create(options), clients.Object, new TestClock(Now), NullLogger<NativePushClient>.Instance), service);
    }

    private static (NativePushOptions Options, RSA Key) FcmOptions()
    {
        RSA key = RSA.Create(2048);
        string json = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["project_id"] = "lanyard-test",
            ["client_email"] = "push@lanyard-test.iam.gserviceaccount.com",
            ["token_uri"] = "https://oauth2.googleapis.com/token",
            ["private_key"] = key.ExportPkcs8PrivateKeyPem()
        });
        return (new NativePushOptions { FcmServiceAccountJson = json }, key);
    }

    private static HttpResponseMessage FcmAnswer(HttpRequestMessage request, HttpStatusCode sendStatus, string sendBody = "{}") =>
        request.RequestUri!.Host == "oauth2.googleapis.com"
            ? Json(HttpStatusCode.OK, """{"access_token":"ya29.test","expires_in":3599}""")
            : Json(sendStatus, sendBody);

    private static JsonNode JwtPart(string jwt, int index)
    {
        string part = jwt.Split('.')[index].Replace('-', '+').Replace('_', '/');
        return JsonNode.Parse(Convert.FromBase64String(part.PadRight(part.Length + ((4 - part.Length % 4) % 4), '=')))!;
    }

    [TestMethod]
    public async Task Fcm_SignsInWithTheServiceAccount_ThenSendsTheMessage()
    {
        (NativePushOptions options, RSA key) = FcmOptions();
        (NativePushClient client, FakeService service) = Client(options, (request, _) => FcmAnswer(request, HttpStatusCode.OK));

        Assert.IsTrue(client.IsConfigured(NativePushPlatform.Fcm));
        Assert.IsFalse(client.IsConfigured(NativePushPlatform.Apns));
        Assert.AreEqual(NativePushResult.Delivered, await client.SendAsync(NativePushPlatform.Fcm, FcmToken, Content));
        await client.SendAsync(NativePushPlatform.Fcm, FcmToken, Content);

        // One sign-in, reused for the second send.
        Assert.AreEqual(1, service.Requests.Count(x => x.Request.RequestUri!.Host == "oauth2.googleapis.com"));
        string assertion = service.Requests[0].Body.Split("assertion=")[1];
        string[] parts = Uri.UnescapeDataString(assertion).Split('.');
        Assert.IsTrue(key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Convert.FromBase64String(Pad(parts[2])), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.AreEqual("https://www.googleapis.com/auth/firebase.messaging", JwtPart(Uri.UnescapeDataString(assertion), 1)["scope"]!.GetValue<string>());

        (HttpRequestMessage send, string body) = service.Requests[1];
        Assert.AreEqual("https://fcm.googleapis.com/v1/projects/lanyard-test/messages:send", send.RequestUri!.ToString());
        Assert.AreEqual("ya29.test", send.Headers.Authorization!.Parameter);
        JsonNode message = JsonNode.Parse(body)!["message"]!;
        Assert.AreEqual(FcmToken, message["token"]!.GetValue<string>());
        Assert.AreEqual("You're working tomorrow", message["notification"]!["title"]!.GetValue<string>());
        Assert.AreEqual("/rota", message["data"]!["url"]!.GetValue<string>());
        Assert.AreEqual("HIGH", message["android"]!["priority"]!.GetValue<string>());
        Assert.AreEqual("43200s", message["android"]!["ttl"]!.GetValue<string>());
        Assert.AreEqual("shift-reminder-20261202", message["android"]!["notification"]!["tag"]!.GetValue<string>());
    }

    private static string Pad(string base64Url)
    {
        string s = base64Url.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + ((4 - s.Length % 4) % 4), '=');
    }

    [TestMethod]
    public async Task Fcm_Answers_MapToKeepOrRemove()
    {
        (NativePushOptions options, _) = FcmOptions();

        async Task<NativePushResult> SendWith(HttpStatusCode status, string body) =>
            await Client(options, (request, _) => FcmAnswer(request, status, body)).Client.SendAsync(NativePushPlatform.Fcm, FcmToken, Content);

        const string unregistered = """{"error":{"code":404,"status":"NOT_FOUND","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}""";
        const string mismatch = """{"error":{"code":403,"details":[{"errorCode":"SENDER_ID_MISMATCH"}]}}""";

        Assert.AreEqual(NativePushResult.Gone, await SendWith(HttpStatusCode.NotFound, unregistered));
        Assert.AreEqual(NativePushResult.Gone, await SendWith(HttpStatusCode.Forbidden, mismatch));
        Assert.AreEqual(NativePushResult.Rejected, await SendWith(HttpStatusCode.BadRequest, """{"error":{"code":400,"status":"INVALID_ARGUMENT"}}"""));
        Assert.AreEqual(NativePushResult.Rejected, await SendWith(HttpStatusCode.Unauthorized, "{}"));
        Assert.AreEqual(NativePushResult.Failed, await SendWith(HttpStatusCode.ServiceUnavailable, "{}"));
    }

    private static (NativePushOptions Options, ECDsa Key) ApnsOptions()
    {
        ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (new NativePushOptions { ApnsKeyId = "KEY1234567", ApnsTeamId = "TEAM123456", ApnsPrivateKey = key.ExportPkcs8PrivateKeyPem() }, key);
    }

    [TestMethod]
    public async Task Apns_SendsWithAProviderToken_TopicAndCollapseId()
    {
        (NativePushOptions options, ECDsa key) = ApnsOptions();
        (NativePushClient client, FakeService service) = Client(options, (_, _) => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.AreEqual(NativePushResult.Delivered, await client.SendAsync(NativePushPlatform.Apns, ApnsToken, Content));

        (HttpRequestMessage request, string body) = service.Requests.Single();
        Assert.AreEqual($"https://api.push.apple.com/3/device/{ApnsToken}", request.RequestUri!.ToString());
        Assert.AreEqual(HttpVersion.Version20, request.Version);
        Assert.AreEqual("uk.co.benjaminmercer.lanyard", request.Headers.GetValues("apns-topic").Single());
        Assert.AreEqual("alert", request.Headers.GetValues("apns-push-type").Single());
        Assert.AreEqual("10", request.Headers.GetValues("apns-priority").Single());
        Assert.AreEqual("shift-reminder-20261202", request.Headers.GetValues("apns-collapse-id").Single());

        string jwt = request.Headers.Authorization!.Parameter!;
        string[] parts = jwt.Split('.');
        Assert.AreEqual("KEY1234567", JwtPart(jwt, 0)["kid"]!.GetValue<string>());
        Assert.AreEqual("TEAM123456", JwtPart(jwt, 1)["iss"]!.GetValue<string>());
        Assert.IsTrue(key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Convert.FromBase64String(Pad(parts[2])), HashAlgorithmName.SHA256));

        JsonNode payload = JsonNode.Parse(body)!;
        Assert.AreEqual("You're working tomorrow", payload["aps"]!["alert"]!["title"]!.GetValue<string>());
        Assert.AreEqual("/rota", payload["url"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task Apns_Answers_MapToKeepOrRemove()
    {
        (NativePushOptions options, _) = ApnsOptions();

        async Task<NativePushResult> SendWith(HttpStatusCode status, string reason) =>
            await Client(options, (_, _) => Json(status, $$"""{"reason":"{{reason}}"}""")).Client.SendAsync(NativePushPlatform.Apns, ApnsToken, Content);

        Assert.AreEqual(NativePushResult.Gone, await SendWith(HttpStatusCode.Gone, "Unregistered"));
        Assert.AreEqual(NativePushResult.Gone, await SendWith(HttpStatusCode.BadRequest, "BadDeviceToken"));
        Assert.AreEqual(NativePushResult.Rejected, await SendWith(HttpStatusCode.Forbidden, "InvalidProviderToken"));
        Assert.AreEqual(NativePushResult.Rejected, await SendWith(HttpStatusCode.BadRequest, "PayloadTooLarge"));
        Assert.AreEqual(NativePushResult.Failed, await SendWith(HttpStatusCode.TooManyRequests, "TooManyRequests"));
    }

    [TestMethod]
    public void Client_BadKeys_AreTreatedAsNotConfigured()
    {
        (NativePushClient client, _) = Client(
            new NativePushOptions { FcmServiceAccountJson = "{not json", ApnsKeyId = "K", ApnsTeamId = "T", ApnsPrivateKey = "not a key" },
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.IsFalse(client.IsAnyConfigured);
    }
}
