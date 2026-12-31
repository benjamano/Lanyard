using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lanyard.Application.Services.Common;
using Lib.Net.Http.WebPush;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services.Notifications;

// Sends pushes to the iPhone and Android apps: Android through Firebase Cloud Messaging (HTTP v1),
// iPhone through Apple Push Notification service. Both authenticate with short-lived signed tokens
// made here from the keys in NativePushOptions, so no Firebase or Apple SDK is needed:
//   FCM   a service-account JWT (RS256) exchanged for a Google OAuth access token
//   APNs  a provider JWT (ES256), reused for 50 minutes (Apple wants 20-60)
// What each service answers decides what happens to the device (WebPushSender acts on it):
//   FCM  200 delivered; UNREGISTERED / SENDER_ID_MISMATCH gone; 400/401/403 rejected; else failed
//   APNs 200 delivered; 410, or 400 BadDeviceToken / DeviceTokenNotForTopic gone; 400/403 rejected;
//        else failed
// Singleton: the access token and provider JWT are cached between sends.
public sealed class NativePushClient : INativePushClient
{
    public const string FcmHttpClientName = "NativePush.Fcm";
    public const string ApnsHttpClientName = "NativePush.Apns";

    private const string FcmScope = "https://www.googleapis.com/auth/firebase.messaging";
    private const int MaxBodyLength = 600;

    private readonly NativePushOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<NativePushClient> _logger;

    private readonly FcmAccount? _fcm;
    private readonly ECDsa? _apnsKey;

    private readonly SemaphoreSlim _fcmTokenLock = new(1, 1);
    private string? _fcmAccessToken;
    private DateTimeOffset _fcmAccessTokenExpires;

    private readonly Lock _apnsJwtLock = new();
    private string? _apnsJwt;
    private DateTimeOffset _apnsJwtIssued;

    public NativePushClient(IOptions<NativePushOptions> options, IHttpClientFactory httpClientFactory, TimeProvider timeProvider, ILogger<NativePushClient> logger)
    {
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider;
        _logger = logger;
        _logger.LogMistyped(_options.Mistyped);

        _fcm = FcmAccount.TryRead(_options.FcmServiceAccountJson, logger);
        _apnsKey = TryReadApnsKey(_options, logger);
    }

    public bool IsConfigured(NativePushPlatform platform) => platform switch
    {
        NativePushPlatform.Fcm => _fcm is not null,
        NativePushPlatform.Apns => _apnsKey is not null,
        _ => false
    };

    public bool IsAnyConfigured => _fcm is not null || _apnsKey is not null;

    public async Task<NativePushResult> SendAsync(NativePushPlatform platform, string token, PushContent content, CancellationToken cancellationToken = default)
    {
        try
        {
            return platform switch
            {
                NativePushPlatform.Fcm when _fcm is not null => await SendFcmAsync(_fcm, token, content, cancellationToken),
                NativePushPlatform.Apns when _apnsKey is not null => await SendApnsAsync(token, content, cancellationToken),
                _ => NativePushResult.Rejected
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Couldn't send a {Platform} push: {Error}", platform, ex.Message);
            return NativePushResult.Failed;
        }
    }

    // ---- Firebase Cloud Messaging (Android)

    private async Task<NativePushResult> SendFcmAsync(FcmAccount account, string token, PushContent content, CancellationToken cancellationToken)
    {
        string accessToken = await GetFcmAccessTokenAsync(account, cancellationToken);
        HttpClient client = _httpClientFactory.CreateClient(FcmHttpClientName);

        // Data as well as the notification, so a tap can open the right page (lanyardPush.js reads
        // data.url). The tag replaces an older notification with the same tag, as on the web.
        var message = new
        {
            message = new
            {
                token,
                notification = new { title = content.Title, body = Shorten(content.Body) },
                data = new Dictionary<string, string> { ["url"] = content.Url, ["tag"] = content.Tag },
                android = new
                {
                    priority = content.Urgency == PushMessageUrgency.High ? "HIGH" : "NORMAL",
                    ttl = $"{(long)content.TimeToLive.TotalSeconds}s",
                    collapse_key = content.Tag,
                    // The app's status-bar icon and channel (src/Lanyard.Mobile/android, MainActivity).
                    notification = new { tag = content.Tag, icon = "ic_stat_lanyard", color = "#171717", channel_id = "lanyard" }
                }
            }
        };

        using HttpRequestMessage request = new(HttpMethod.Post, $"https://fcm.googleapis.com/v1/projects/{account.ProjectId}/messages:send")
        {
            Content = JsonContent.Create(message)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return NativePushResult.Delivered;
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string? errorCode = FcmErrorCode(body);

        if (errorCode is "UNREGISTERED" or "SENDER_ID_MISMATCH" || response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("Android device token is no longer registered ({ErrorCode}); removing it", errorCode ?? "404");
            return NativePushResult.Gone;
        }

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (response.StatusCode != HttpStatusCode.BadRequest)
            {
                // A stale access token: get a new one next time.
                _fcmAccessToken = null;
            }

            _logger.LogError("Firebase refused an Android push with {Status} {ErrorCode}: {Body}. Check Push__Native__FcmServiceAccountJson",
                (int)response.StatusCode, errorCode, body);
            return NativePushResult.Rejected;
        }

        _logger.LogWarning("Firebase couldn't take an Android push ({Status}): {Body}", (int)response.StatusCode, body);
        return NativePushResult.Failed;
    }

    private static string? FcmErrorCode(string body)
    {
        try
        {
            JsonNode? details = JsonNode.Parse(body)?["error"]?["details"];

            return details?.AsArray()
                .Select(x => x?["errorCode"]?.GetValue<string>())
                .FirstOrDefault(x => x is not null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<string> GetFcmAccessTokenAsync(FcmAccount account, CancellationToken cancellationToken)
    {
        await _fcmTokenLock.WaitAsync(cancellationToken);

        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (_fcmAccessToken is not null && now < _fcmAccessTokenExpires)
            {
                return _fcmAccessToken;
            }

            long issued = now.ToUnixTimeSeconds();
            string assertion = Jwt(
                new { alg = "RS256", typ = "JWT" },
                new { iss = account.ClientEmail, scope = FcmScope, aud = account.TokenUri, iat = issued, exp = issued + 3600 },
                data => account.Key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

            HttpClient client = _httpClientFactory.CreateClient(FcmHttpClientName);
            using FormUrlEncodedContent form = new(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion
            });

            using HttpResponseMessage response = await client.PostAsync(account.TokenUri, form, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Google refused the Firebase service account ({(int)response.StatusCode}): {body}");
            }

            JsonNode? json = JsonNode.Parse(body);
            string accessToken = json?["access_token"]?.GetValue<string>()
                ?? throw new InvalidOperationException("Google's token response had no access_token.");
            int expiresIn = json?["expires_in"]?.GetValue<int>() ?? 3600;

            // Renewed five minutes early so a send never goes out with a token about to lapse.
            _fcmAccessToken = accessToken;
            _fcmAccessTokenExpires = now.AddSeconds(Math.Max(60, expiresIn - 300));

            return accessToken;
        }
        finally
        {
            _fcmTokenLock.Release();
        }
    }

    // ---- Apple Push Notification service (iPhone)

    private async Task<NativePushResult> SendApnsAsync(string token, PushContent content, CancellationToken cancellationToken)
    {
        HttpClient client = _httpClientFactory.CreateClient(ApnsHttpClientName);
        string host = _options.ApnsUseSandbox ? "api.sandbox.push.apple.com" : "api.push.apple.com";

        var payload = new Dictionary<string, object>
        {
            ["aps"] = new Dictionary<string, object>
            {
                ["alert"] = new { title = content.Title, body = Shorten(content.Body) },
                ["sound"] = "default",
                ["thread-id"] = content.Tag
            },
            ["url"] = content.Url
        };

        using HttpRequestMessage request = new(HttpMethod.Post, $"https://{host}/3/device/{token}")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("bearer", GetApnsJwt());
        request.Headers.Add("apns-topic", _options.ApnsBundleId);
        request.Headers.Add("apns-push-type", "alert");
        request.Headers.Add("apns-priority", content.Urgency == PushMessageUrgency.High ? "10" : "5");
        request.Headers.Add("apns-expiration", _timeProvider.GetUtcNow().Add(content.TimeToLive).ToUnixTimeSeconds().ToString());

        // A newer notification with the same tag replaces the older one (at most 64 bytes).
        if (!string.IsNullOrEmpty(content.Tag) && Encoding.UTF8.GetByteCount(content.Tag) <= 64)
        {
            request.Headers.Add("apns-collapse-id", content.Tag);
        }

        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return NativePushResult.Delivered;
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string? reason = ApnsReason(body);

        if (response.StatusCode == HttpStatusCode.Gone || reason is "BadDeviceToken" or "DeviceTokenNotForTopic" or "Unregistered")
        {
            _logger.LogInformation("iPhone device token is no longer valid ({Reason}); removing it", reason ?? "410");
            return NativePushResult.Gone;
        }

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
        {
            if (reason is "ExpiredProviderToken" or "InvalidProviderToken")
            {
                lock (_apnsJwtLock)
                {
                    _apnsJwt = null;
                }
            }

            _logger.LogError("Apple refused an iPhone push with {Status} {Reason}. Check the Push__Native__Apns settings", (int)response.StatusCode, reason);
            return NativePushResult.Rejected;
        }

        _logger.LogWarning("Apple couldn't take an iPhone push ({Status} {Reason})", (int)response.StatusCode, reason);
        return NativePushResult.Failed;
    }

    private static string? ApnsReason(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["reason"]?.GetValue<string>();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string GetApnsJwt()
    {
        lock (_apnsJwtLock)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (_apnsJwt is null || now - _apnsJwtIssued > TimeSpan.FromMinutes(50))
            {
                _apnsJwt = Jwt(
                    new { alg = "ES256", kid = _options.ApnsKeyId },
                    new { iss = _options.ApnsTeamId, iat = now.ToUnixTimeSeconds() },
                    data => _apnsKey!.SignData(data, HashAlgorithmName.SHA256));
                _apnsJwtIssued = now;
            }

            return _apnsJwt;
        }
    }

    // ---- shared

    private static string Shorten(string text) =>
        text.Length <= MaxBodyLength ? text : string.Concat(text.AsSpan(0, MaxBodyLength - 1), "…");

    private static string Jwt(object header, object claims, Func<byte[], byte[]> sign)
    {
        string unsigned = $"{Base64Url(JsonSerializer.SerializeToUtf8Bytes(header))}.{Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims))}";
        return $"{unsigned}.{Base64Url(sign(Encoding.ASCII.GetBytes(unsigned)))}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ECDsa? TryReadApnsKey(NativePushOptions options, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(options.ApnsPrivateKey) || string.IsNullOrWhiteSpace(options.ApnsKeyId) || string.IsNullOrWhiteSpace(options.ApnsTeamId))
        {
            return null;
        }

        try
        {
            ECDsa key = ECDsa.Create();
            key.ImportFromPem(options.ApnsPrivateKey.Replace("\\n", "\n"));
            return key;
        }
        catch (Exception ex)
        {
            logger.LogError("Push__Native__ApnsPrivateKey isn't a readable .p8 key, so iPhone pushes are off: {Error}", ex.Message);
            return null;
        }
    }

    private sealed record FcmAccount(string ProjectId, string ClientEmail, string TokenUri, RSA Key)
    {
        public static FcmAccount? TryRead(string? json, ILogger logger)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                JsonNode node = JsonNode.Parse(json) ?? throw new InvalidOperationException("empty");
                string projectId = node["project_id"]!.GetValue<string>();
                string clientEmail = node["client_email"]!.GetValue<string>();
                string tokenUri = node["token_uri"]?.GetValue<string>() ?? "https://oauth2.googleapis.com/token";
                RSA key = RSA.Create();
                key.ImportFromPem(node["private_key"]!.GetValue<string>());

                return new FcmAccount(projectId, clientEmail, tokenUri, key);
            }
            catch (Exception ex)
            {
                logger.LogError("Push__Native__FcmServiceAccountJson isn't a readable Firebase service account, so Android pushes are off: {Error}", ex.Message);
                return null;
            }
        }
    }
}
