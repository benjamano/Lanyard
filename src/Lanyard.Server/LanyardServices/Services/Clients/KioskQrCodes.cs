using Lanyard.Application.Services.Common;

namespace Lanyard.Application.Services;

/// <summary>
/// The QR codes on kiosk sign-in screens. A code stands for the one open page showing it, so scanning
/// it signs somebody in there and nowhere else, and it's gone when that page is.
/// </summary>
public interface IKioskQrCodes
{
    // The code a page is showing no longer works for the next phone, so it needs a new one.
    event Action<KioskPage>? OnSpent;

    string Issue(KioskPage page);
    KioskPage? Peek(string? code, string? holdKey);
    KioskPage? Consume(string? code, string? holdKey);

    // For a phone that has to sign in to Lanyard first. See RotatingCodes.Hold.
    string? Hold(string? code);
}

public class KioskQrCodes(TimeProvider timeProvider) : IKioskQrCodes
{
    private readonly RotatingCodes<KioskPage> _codes = new(timeProvider);

    public event Action<KioskPage>? OnSpent
    {
        add => _codes.OnSpent += value;
        remove => _codes.OnSpent -= value;
    }

    public string Issue(KioskPage page) => _codes.Issue(page);

    public KioskPage? Peek(string? code, string? holdKey) => _codes.TryPeek(code, holdKey, out KioskPage? page) && !page.Closed ? page : null;

    public KioskPage? Consume(string? code, string? holdKey) => _codes.TryConsume(code, holdKey, out KioskPage? page) && !page.Closed ? page : null;

    public string? Hold(string? code) => _codes.Hold(code);
}
