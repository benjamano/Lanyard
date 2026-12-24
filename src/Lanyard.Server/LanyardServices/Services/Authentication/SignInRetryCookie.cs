using Microsoft.AspNetCore.Http;

namespace Lanyard.Application.Services.Authentication;

/// <summary>
/// What someone typed into the sign-in form, kept for a few minutes after a failed attempt so the
/// page that comes back still has their username and location in it. The form is a plain HTML post
/// that redirects back to <c>/login</c>, so nothing else carries them across. A cookie rather than
/// the query string: a username in the address ends up in history and server logs. Never the password.
/// </summary>
public static class SignInRetryCookie
{
    public const string CookieName = "lanyard.signin-retry";

    // Only the sign-in page reads it.
    private const string CookiePath = "/login";
    private const int MaxUsernameLength = 256;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public sealed record Retry(string? Username, int? LocationId);

    /// <summary>"12|sam" or "|sam": the location (if one was chosen), a bar, then the username as typed.</summary>
    public static string Encode(string? username, int? locationId)
    {
        string name = (username ?? string.Empty).Trim();

        if (name.Length > MaxUsernameLength)
        {
            name = string.Empty;
        }

        return $"{locationId}|{name}";
    }

    public static Retry? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        int bar = value.IndexOf('|');

        if (bar < 0)
        {
            return null;
        }

        int? locationId = int.TryParse(value.AsSpan(0, bar), out int parsed) && parsed > 0 ? parsed : null;
        string username = value[(bar + 1)..].Trim();

        if (username.Length > MaxUsernameLength)
        {
            username = string.Empty;
        }

        return username.Length == 0 && locationId is null
            ? null
            : new Retry(username.Length == 0 ? null : username, locationId);
    }

    public static Retry? Read(HttpRequest request) => Parse(request.Cookies[CookieName]);

    public static void Append(HttpResponse response, string? username, int? locationId)
    {
        response.Cookies.Append(CookieName, Encode(username, locationId), Options(response, DateTimeOffset.UtcNow.Add(Lifetime)));
    }

    public static void Clear(HttpResponse response)
    {
        response.Cookies.Delete(CookieName, Options(response, null));
    }

    private static CookieOptions Options(HttpResponse response, DateTimeOffset? expires) => new()
    {
        Expires = expires,
        IsEssential = true,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = response.HttpContext.Request.IsHttps,
        Path = CookiePath
    };
}
