using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

// Proving who somebody at a kiosk is. Once that's done, IKioskSessionService holds the sign-in.
public interface IKioskSignInService
{
    // The names to pick from before typing a PIN: today's staff at the kiosk's location.
    Task<Result<List<TerminalChecklistPerson>>> GetPeopleAsync(KioskPage page);

    Task<Result<KioskSession>> SignInWithPinAsync(KioskPage page, string userId, string pin);

    // The code behind the QR code on the page's screen. A new one is needed every RotatingCodes.ShownFor.
    Task<Result<string>> IssueQrCodeAsync(KioskPage page);

    // Keeps a code for a phone that has to sign in first, returning the key it then needs.
    string? HoldQrCode(string code);

    // Where a scanned code would sign in, without using it up. Null once it has expired.
    Task<Result<KioskQrPlace?>> GetQrPlaceAsync(string code, string? holdKey);

    // userId is whoever is signed in to Lanyard on the phone: the caller has to have checked that.
    Task<Result<KioskPhoneSignIn>> SignInWithQrAsync(string code, string? holdKey, string userId);

    // Their kiosk sign-in as their phone shows it, or null when they aren't signed in on one.
    Task<Result<KioskPhoneSignIn?>> GetPhoneSignInAsync(string userId);

    // Whether any of the company's kiosks takes a PIN, which gives a PIN a use without the rota.
    Task<Result<bool>> AreKioskPinsUsedAsync();
}

public class KioskSignInService(
    IDbContextFactory<ApplicationDbContext> factory,
    IKioskSessionService sessions,
    IKioskPinThrottle throttle,
    IClockInPinService pins,
    ITerminalEphemeralTokenService tokens,
    IVideoStreamTokenService viewerTokens,
    IKioskQrCodes qrCodes,
    TimeProvider timeProvider,
    ILogger<KioskSignInService> logger) : IKioskSignInService
{
    private const string NoQr = "This screen doesn't take QR codes.";

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<Result<List<TerminalChecklistPerson>>> GetPeopleAsync(KioskPage page)
    {
        try
        {
            Result<KioskSignInScreen> screen = await PinScreenAsync(page);

            return screen.IsSuccess && screen.Data is not null
                ? Result<List<TerminalChecklistPerson>>.Ok(await PeopleAsync(screen.Data))
                : Result<List<TerminalChecklistPerson>>.Fail(screen.Error ?? "Couldn't load the names.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load who can sign in on kiosk {ClientId}", page.Screen.ClientId);
            return Result<List<TerminalChecklistPerson>>.Fail("Couldn't load the names.");
        }
    }

    public async Task<Result<KioskSession>> SignInWithPinAsync(KioskPage page, string userId, string pin)
    {
        try
        {
            Result<KioskSignInScreen> screen = await PinScreenAsync(page);

            if (!screen.IsSuccess || screen.Data is null)
            {
                return Result<KioskSession>.Fail(screen.Error ?? "Couldn't sign you in. Try again.");
            }

            if (throttle.LockedUntil(page.Screen) is DateTime screenLockedUntil)
            {
                return Result<KioskSession>.Fail(ClockInPinCheck.TooManyWrongPins(screenLockedUntil, Now, screen.Data.WithQr));
            }

            // Only somebody on the list, so nobody else's PIN can be guessed at or locked from here.
            if (!(await PeopleAsync(screen.Data)).Any(x => x.UserId == userId))
            {
                return Result<KioskSession>.Fail("You're not on today's list.");
            }

            Result<bool> checkedPin = await ClockInPinCheck.CheckAsync(
                pins, tokens, Now, logger, userId, pin,
                $"kiosk {page.Screen.ClientId} screen {page.Screen.DisplayIndex}", screen.Data.WithQr,
                onWrongPin: () => throttle.RegisterFailure(page.Screen),
                screenLockedUntil: () => throttle.LockedUntil(page.Screen));

            if (!checkedPin.IsSuccess)
            {
                return Result<KioskSession>.Fail(checkedPin.Error ?? "Couldn't check your PIN.");
            }

            return await sessions.StartAsync(page, userId, KioskSignInMethod.Pin);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to sign in with a PIN on kiosk {ClientId}", page.Screen.ClientId);
            return Result<KioskSession>.Fail("Couldn't sign you in. Try again.");
        }
    }

    public async Task<Result<string>> IssueQrCodeAsync(KioskPage page)
    {
        Result<KioskSignInScreen> screen = await ReadyScreenAsync(page);

        return screen.Data is not { } ready ? Result<string>.Fail(screen.Error ?? "Couldn't make a QR code.")
            : !ready.WithQr ? Result<string>.Fail(NoQr)
            : Result<string>.Ok(qrCodes.Issue(page));
    }

    public string? HoldQrCode(string code) => qrCodes.Hold(code);

    public async Task<Result<KioskQrPlace?>> GetQrPlaceAsync(string code, string? holdKey)
    {
        if (qrCodes.Peek(code, holdKey) is not KioskPage page)
        {
            return Result<KioskQrPlace?>.Ok(null);
        }

        Result<KioskSignInScreen> screen = await ReadyScreenAsync(page);

        return screen.Data is KioskSignInScreen ready
            ? ready.WithQr ? Result<KioskQrPlace?>.Ok(new KioskQrPlace(ready.KioskName, ready.LocationName)) : Result<KioskQrPlace?>.Fail(NoQr)
            : Result<KioskQrPlace?>.Fail(screen.Error ?? "Couldn't load this kiosk.");
    }

    public async Task<Result<KioskPhoneSignIn>> SignInWithQrAsync(string code, string? holdKey, string userId)
    {
        if (qrCodes.Consume(code, holdKey) is not KioskPage page)
        {
            return Result<KioskPhoneSignIn>.Fail("This code has expired.");
        }

        // Everything about the person, the kiosk and the method is checked there.
        Result<KioskSession> started = await sessions.StartAsync(page, userId, KioskSignInMethod.Qr);

        if (!started.IsSuccess)
        {
            return Result<KioskPhoneSignIn>.Fail(started.Error ?? "Couldn't sign you in. Try again.");
        }

        Result<KioskPhoneSignIn?> now = await GetPhoneSignInAsync(userId);

        return now.Data is KioskPhoneSignIn signIn
            ? Result<KioskPhoneSignIn>.Ok(signIn)
            : Result<KioskPhoneSignIn>.Fail(now.Error ?? "You were signed out again straight away. Look at the kiosk.");
    }

    public async Task<Result<KioskPhoneSignIn?>> GetPhoneSignInAsync(string userId)
    {
        if (sessions.OfPerson(userId) is not KioskSession session)
        {
            return Result<KioskPhoneSignIn?>.Ok(null);
        }

        Result<KioskSignInScreen?> screen = await sessions.GetScreenAsync(session.Screen.ClientId, session.Screen.DisplayIndex);

        return !screen.IsSuccess ? Result<KioskPhoneSignIn?>.Fail(screen.Error ?? "Couldn't load this kiosk.")
            // Sign-in was switched off there a moment ago, which signs them out.
            : screen.Data is not KioskSignInScreen on ? Result<KioskPhoneSignIn?>.Ok(null)
            : Result<KioskPhoneSignIn?>.Ok(new KioskPhoneSignIn(session.SignInId, session.Screen, on.KioskName, on.LocationName, on.HasInput, session.StartedAtUtc, session.IdleEndsAtUtc));
    }

    public async Task<Result<bool>> AreKioskPinsUsedAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            return Result<bool>.Ok(await ctx.Clients
                .AsNoTracking()
                .TagWith("Whether any of the company's kiosks takes a sign-in PIN, for showing the PIN card")
                .TagWithCallSite()
                .AnyAsync(x => x.SignInEnabled && x.SignInWithPin));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to check whether any kiosk takes PINs");
            return Result<bool>.Fail("Couldn't check whether any kiosk takes PINs.");
        }
    }

    private async Task<Result<KioskSignInScreen>> PinScreenAsync(KioskPage page)
    {
        Result<KioskSignInScreen> screen = await ReadyScreenAsync(page);

        return screen.Data is { WithPin: false } or { HasInput: false } ? Result<KioskSignInScreen>.Fail("This screen doesn't take PINs.") : screen;
    }

    // A screen somebody can sign in on now, whichever way.
    private async Task<Result<KioskSignInScreen>> ReadyScreenAsync(KioskPage page)
    {
        // Staff names are only for the kiosk itself, not for anybody holding its address.
        if (!viewerTokens.ValidateViewerToken(page.Screen.ClientId, page.ViewerToken))
        {
            return Result<KioskSignInScreen>.Fail("This screen can't be signed in on. Restart the kiosk.");
        }

        Result<KioskSignInScreen?> screen = await sessions.GetScreenAsync(page.Screen.ClientId, page.Screen.DisplayIndex);

        if (!screen.IsSuccess)
        {
            return Result<KioskSignInScreen>.Fail(screen.Error ?? "Couldn't load this screen's sign-in.");
        }

        return screen.Data switch
        {
            null => Result<KioskSignInScreen>.Fail("Sign-in is switched off on this screen."),
            { Problem: string problem } => Result<KioskSignInScreen>.Fail(problem),
            KioskSignInScreen ready => Result<KioskSignInScreen>.Ok(ready)
        };
    }

    private async Task<List<TerminalChecklistPerson>> PeopleAsync(KioskSignInScreen screen)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

        return await PeopleAtLocation.TodayAsync(ctx, screen.LocationId!.Value, Now);
    }
}
