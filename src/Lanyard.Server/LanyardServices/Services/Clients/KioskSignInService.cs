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
    TimeProvider timeProvider,
    ILogger<KioskSignInService> logger) : IKioskSignInService
{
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
            { WithPin: false } or { HasInput: false } => Result<KioskSignInScreen>.Fail("This screen doesn't take PINs."),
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
