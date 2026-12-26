using System.Diagnostics.CodeAnalysis;

namespace Lanyard.Application.Services.Agents;

// Where a sign-in code may be sent: https, or http to the person's own computer, and only to an
// address the app gave beforehand, character for character.
public static class AgentRedirectUri
{
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    public static bool IsAllowed([NotNullWhen(true)] string? value) => TryParse(value, out _);

    public static bool IsLoopback(string value) => TryParse(value, out Uri? uri) && IsLoopback(uri);

    public static bool IsLoopbackHost(string host) => LoopbackHosts.Contains(host);

    // The one exception to an exact match: an app on a computer listens on whichever port is free, so
    // a loopback address matches with any port (RFC 8252 7.3).
    public static bool Matches(string registered, string requested)
    {
        if (!TryParse(registered, out Uri? known) || !TryParse(requested, out Uri? asked))
        {
            return false;
        }

        return string.Equals(registered, requested, StringComparison.Ordinal)
            || (IsLoopback(known) && IsLoopback(asked) && known.Host == asked.Host
                && string.Equals(WithoutPort(known, registered), WithoutPort(asked, requested), StringComparison.Ordinal));
    }

    private static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;

        // Printable ASCII only: the address goes into a Location header and is shown to a person.
        return !string.IsNullOrEmpty(value) && value.Length <= Infrastructure.Models.AgentOAuthClient.MaxRedirectUriLength
            && value.All(x => x is > ' ' and <= '~') && !value.Contains('\\') && !value.Contains('#')
            && Uri.TryCreate(value, UriKind.Absolute, out uri)
            && uri.UserInfo.Length == 0
            && uri.Host.Length > 0
            && (uri.Scheme == Uri.UriSchemeHttps || IsLoopback(uri));
    }

    private static bool IsLoopback(Uri uri) => uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri.Host);

    // As typed after the host and port, so nothing is normalised away before comparing.
    private static string WithoutPort(Uri uri, string original)
    {
        string rest = original[(original.IndexOf("://", StringComparison.Ordinal) + 3)..];
        int end = rest.IndexOfAny(['/', '?']);

        return $"{uri.Host}{(end < 0 ? string.Empty : rest[end..])}";
    }
}
