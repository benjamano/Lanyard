using Lanyard.Infrastructure.DTO.Clients;

namespace Lanyard.Application.Services;

/// <summary>
/// One open page showing one kiosk screen. A sign-in belongs to this object, not to the kiosk or its
/// address: it only ever lives in the page's own circuit on the server, so another browser that opens
/// a copied kiosk address gets a different one and sees a signed-out screen. Get it from
/// <see cref="IKioskSessionService.OpenPage"/>. Never persist it or pass it to the browser.
/// </summary>
public sealed class KioskPage
{
    internal KioskPage(KioskScreenKey screen, DateTime nowUtc)
    {
        Screen = screen;
        LastSeenUtc = nowUtc;
    }

    public KioskScreenKey Screen { get; }

    internal DateTime LastSeenUtc { get; set; }
    internal bool Closed { get; set; }
}
