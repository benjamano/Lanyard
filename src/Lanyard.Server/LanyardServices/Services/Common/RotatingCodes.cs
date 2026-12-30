using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Lanyard.Application.Services.Common;

/// <summary>
/// The codes behind a QR code that changes every so often: random, used once, and accepted a little
/// longer than each is shown. Held in memory, as every one of them is worthless within minutes. Each
/// use has an instance of its own, so a code from one is never good for another.
/// </summary>
/// <typeparam name="T">What a code stands for.</typeparam>
public sealed class RotatingCodes<T>(TimeProvider timeProvider) where T : notnull
{
    /// <summary>How long each code is shown for.</summary>
    public static readonly TimeSpan ShownFor = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    /// <summary>How long a code is kept for a phone that has to sign in first.</summary>
    public static readonly TimeSpan SignInHold = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A code on show has been used, or kept for one phone, so nobody else can use it: time for a new
    /// one. Handlers run on whichever thread caused it.
    /// </summary>
    public event Action<T>? OnSpent;

    private sealed record Entry(T Value, DateTime ExpiresUtc, string? HoldKey);

    private readonly ConcurrentDictionary<string, Entry> _codes = new();

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    public string Issue(T value)
    {
        foreach (KeyValuePair<string, Entry> entry in _codes.Where(x => x.Value.ExpiresUtc <= Now))
        {
            _codes.TryRemove(entry.Key, out _);
        }

        string code = NewToken();
        _codes[code] = new Entry(value, Now.Add(Lifetime), null);

        return code;
    }

    public bool TryPeek(string? code, string? holdKey, [MaybeNullWhen(false)] out T value)
    {
        value = default;

        if (string.IsNullOrEmpty(code) || !_codes.TryGetValue(code, out Entry? entry) || !IsUsable(entry, holdKey))
        {
            return false;
        }

        value = entry.Value;
        return true;
    }

    public bool TryConsume(string? code, string? holdKey, [MaybeNullWhen(false)] out T value)
    {
        value = default;

        if (string.IsNullOrEmpty(code) || !_codes.TryGetValue(code, out Entry? entry) || !IsUsable(entry, holdKey)
            // Removes only the entry just checked, so two presses can't both use it.
            || !_codes.TryRemove(new KeyValuePair<string, Entry>(code, entry)))
        {
            return false;
        }

        value = entry.Value;

        // One kept for a phone was replaced on the screen back then.
        if (entry.HoldKey is null)
        {
            OnSpent?.Invoke(value);
        }

        return true;
    }

    /// <summary>
    /// Keeps a code for <see cref="SignInHold"/>, once. From then on it only works with the key this
    /// returns, so sending the link to somebody else doesn't give them a code that lasts ten minutes.
    /// </summary>
    public string? Hold(string? code)
    {
        if (string.IsNullOrEmpty(code) || !_codes.TryGetValue(code, out Entry? entry) || entry.ExpiresUtc <= Now || entry.HoldKey is not null)
        {
            return null;
        }

        string holdKey = NewToken();

        if (!_codes.TryUpdate(code, entry with { ExpiresUtc = Now.Add(SignInHold), HoldKey = holdKey }, entry))
        {
            return null;
        }

        OnSpent?.Invoke(entry.Value);

        return holdKey;
    }

    private bool IsUsable(Entry entry, string? holdKey) =>
        entry.ExpiresUtc > Now
        && (entry.HoldKey is null
            || (holdKey is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(entry.HoldKey), Encoding.UTF8.GetBytes(holdKey))));

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
