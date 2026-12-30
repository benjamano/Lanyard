using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Lanyard.Application.Services.Authentication;
using Microsoft.AspNetCore.DataProtection;

namespace Lanyard.Application.Services.VideoStreaming;

public class VideoStreamTokenService : IVideoStreamTokenService
{
    // Publisher tokens only need to survive one Edge cold-start; viewer tokens must live as
    // long as a kiosk runs, so their expiry slides forward on every successful validation.
    private static readonly TimeSpan PublisherTokenLifetime = TimeSpan.FromMinutes(5);
    // Sliding: each use gives the kiosk another day, so a notice-board screen edited once a day stays confirmed.
    public static readonly TimeSpan ViewerTokenLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// The longest a viewer token works, however much it's used. Tokens are held in memory, but a
    /// kiosk window keeps its token in its URL for as long as it stays open (the client leaves a
    /// running window alone when it reconnects), so viewer tokens are also signed with the app's
    /// persisted Data Protection keys. After a restart a signed token up to this old is taken back
    /// and slides as before. A page that stays open longer is loaded again well before then (KioskPageService).
    /// </summary>
    public static readonly TimeSpan MaxViewerTokenAge = TimeSpan.FromDays(30);

    private const string ViewerPurpose = "Lanyard.KioskViewerToken.v1";

    private enum TokenPurpose
    {
        Publisher,
        Viewer
    }

    private sealed class TokenEntry
    {
        public required Guid ClientId { get; init; }
        public required TokenPurpose Purpose { get; init; }
        public required DateTime ExpiresUtc { get; set; }

        // A signed viewer token: kept (lapsed) until this, so one left idle past its 24 hours
        // can't come back through the restart path. However much it's used, it stops here too.
        public DateTime? SignedUntilUtc { get; init; }

        // The enrolment a viewer token was given under, if the kiosk had one.
        public Guid? CredentialId { get; init; }
    }

    private readonly ConcurrentDictionary<string, TokenEntry> _tokens = new();
    private readonly ITimeLimitedDataProtector _viewerProtector;
    private readonly TimeProvider _timeProvider;
    private readonly IKioskEnrolments? _enrolments;

    // For tests and callers with no Data Protection: viewer tokens then don't outlive the instance.
    public VideoStreamTokenService() : this(new EphemeralDataProtectionProvider(), TimeProvider.System, null)
    {
    }

    // Null enrolments, for tests: every token's stands.
    public VideoStreamTokenService(IDataProtectionProvider dataProtectionProvider, TimeProvider timeProvider, IKioskEnrolments? enrolments)
    {
        _enrolments = enrolments;
        _viewerProtector = dataProtectionProvider.CreateProtector(ViewerPurpose).ToTimeLimitedDataProtector();
        _timeProvider = timeProvider;
    }

    private DateTime Now => _timeProvider.GetUtcNow().UtcDateTime;

    public string IssuePublisherToken(Guid clientId)
    {
        PruneExpired();

        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        _tokens[token] = new TokenEntry
        {
            ClientId = clientId,
            Purpose = TokenPurpose.Publisher,
            ExpiresUtc = Now.Add(PublisherTokenLifetime)
        };

        return token;
    }

    public bool ValidatePublisherToken(Guid clientId, string? token)
    {
        return ValidateToken(clientId, TokenPurpose.Publisher, token);
    }

    public string IssueViewerToken(Guid clientId, KioskIdentity? enrolment = null)
    {
        PruneExpired();

        DateTime signedUntil = Now.Add(MaxViewerTokenAge);

        // The client id plus random bytes, so two tokens for one kiosk always differ, then the
        // enrolment, so the page can only be given a newer token while that still stands.
        string payload = $"{clientId:N}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";

        if (enrolment is not null && enrolment.ClientId == clientId)
        {
            payload += string.Create(CultureInfo.InvariantCulture, $".{enrolment.CredentialId:N}.{enrolment.CompanyId}");
        }

        string token = _viewerProtector.Protect(payload,
            new DateTimeOffset(signedUntil, TimeSpan.Zero));

        _tokens[token] = new TokenEntry
        {
            ClientId = clientId,
            Purpose = TokenPurpose.Viewer,
            ExpiresUtc = Now.Add(ViewerTokenLifetime),
            SignedUntilUtc = signedUntil,
            CredentialId = enrolment?.ClientId == clientId ? enrolment.CredentialId : null
        };

        return token;
    }

    public bool ValidateViewerToken(Guid clientId, string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        // Not known here: a token this server issued before it restarted.
        if (!_tokens.ContainsKey(token) && Unprotect(clientId, token) is (DateTime signedUntil, ViewerTokenDetails details))
        {
            _tokens.TryAdd(token, new TokenEntry
            {
                ClientId = clientId,
                Purpose = TokenPurpose.Viewer,
                ExpiresUtc = Now.Add(ViewerTokenLifetime),
                SignedUntilUtc = signedUntil,
                CredentialId = details.CredentialId
            });
        }

        return ValidateToken(clientId, TokenPurpose.Viewer, token);
    }

    public ViewerTokenDetails? ReadViewerToken(Guid clientId, string? token) =>
        ValidateViewerToken(clientId, token) ? Unprotect(clientId, token!)?.Details : null;

    // When a signed viewer token for this kiosk stops working and what's in it, or null if it isn't one.
    private (DateTime SignedUntilUtc, ViewerTokenDetails Details)? Unprotect(Guid clientId, string token)
    {
        try
        {
            string payload = _viewerProtector.Unprotect(token, out DateTimeOffset expiration);

            if (expiration.UtcDateTime <= Now || !payload.StartsWith($"{clientId:N}.", StringComparison.Ordinal))
            {
                return null;
            }

            TimeSpan age = MaxViewerTokenAge - (expiration.UtcDateTime - Now);
            string[] parts = payload.Split('.');

            return parts.Length == 4 && Guid.TryParseExact(parts[2], "N", out Guid credentialId)
                && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int companyId)
                ? (expiration.UtcDateTime, new ViewerTokenDetails(age, credentialId, companyId))
                : (expiration.UtcDateTime, new ViewerTokenDetails(age, null, null));
        }
        catch (CryptographicException)
        {
            // Not a viewer token, tampered with, expired, or signed with a key this server doesn't have.
            return null;
        }
    }

    private bool ValidateToken(Guid clientId, TokenPurpose purpose, string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        if (!_tokens.TryGetValue(token, out TokenEntry? entry))
        {
            return false;
        }

        if (entry.ClientId != clientId || entry.Purpose != purpose)
        {
            return false;
        }

        DateTime now = Now;

        if (entry.ExpiresUtc <= now)
        {
            if (entry.SignedUntilUtc is null)
            {
                _tokens.TryRemove(token, out _);
            }

            return false;
        }

        if (purpose == TokenPurpose.Viewer)
        {
            // Every viewer token has a signed limit, which is that long after it was given out.
            if (entry.SignedUntilUtc is not DateTime signedUntil
                || signedUntil <= now
                || _enrolments?.Look(clientId, entry.CredentialId, signedUntil - MaxViewerTokenAge) is KioskEnrolmentStanding.Ended or KioskEnrolmentStanding.Unknown)
            {
                return false;
            }

            entry.ExpiresUtc = now.Add(ViewerTokenLifetime);
        }

        return true;
    }

    private void PruneExpired()
    {
        DateTime nowUtc = Now;

        foreach (KeyValuePair<string, TokenEntry> pair in _tokens)
        {
            if (pair.Value.ExpiresUtc <= nowUtc && (pair.Value.SignedUntilUtc is null || pair.Value.SignedUntilUtc <= nowUtc))
            {
                _tokens.TryRemove(pair.Key, out _);
            }
        }
    }
}
