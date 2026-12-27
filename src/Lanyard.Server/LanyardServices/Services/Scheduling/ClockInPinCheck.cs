using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Scheduling;

// The one way a PIN typed on a shared screen is checked - clocking in, ticking checklists, signing
// in on a kiosk - so wrong tries on any of them count towards the same escalating lockout.
public static class ClockInPinCheck
{
    public static async Task<Result<bool>> CheckAsync(
        IClockInPinService pins, ITerminalEphemeralTokenService tokens, DateTime nowUtc, ILogger logger,
        string userId, string pin, string place, bool canScanInstead, Action? onWrongPin = null, Func<DateTime?>? screenLockedUntil = null)
    {
        if (tokens.PinLockedUntil(userId) is DateTime lockedUntil)
        {
            return Result<bool>.Fail(TooManyWrongPins(lockedUntil, nowUtc, canScanInstead));
        }

        Result<ClockInPinStatus> status = await pins.GetStatusAsync(userId);

        if (status.IsSuccess && status.Data is { HasPin: false })
        {
            return Result<bool>.Fail(canScanInstead
                ? "You haven't set a clock-in PIN yet. Scan the QR code with your phone instead, or ask a manager to set one."
                : "You haven't set a clock-in PIN yet. Set one under My account, or ask a manager to set one.");
        }

        Result<bool> verified = await pins.VerifyPinAsync(userId, pin);

        if (!verified.IsSuccess)
        {
            return Result<bool>.Fail(verified.Error ?? "Couldn't check your PIN.");
        }

        if (!verified.Data)
        {
            onWrongPin?.Invoke();
            DateTime? nowLockedUntil = tokens.RegisterPinFailure(userId);

            if (nowLockedUntil is not null)
            {
                logger.LogWarning("PIN locked for {UserId} after repeated wrong PINs at {Place}", userId, place);
            }

            return Result<bool>.Fail((nowLockedUntil ?? screenLockedUntil?.Invoke()) is DateTime until
                ? TooManyWrongPins(until, nowUtc, canScanInstead)
                : "That PIN isn't right. Try again.");
        }

        // Wrong tries sent at the same moment may have locked them out while this one was being
        // checked. Then the right PIN was a guess among many, so it doesn't count, and the answer is
        // the one a wrong PIN gets: a different one would give the right PIN away.
        if ((tokens.PinLockedUntil(userId) ?? screenLockedUntil?.Invoke()) is DateTime lockedMeanwhile)
        {
            return Result<bool>.Fail(TooManyWrongPins(lockedMeanwhile, nowUtc, canScanInstead));
        }

        tokens.ClearPinFailures(userId);

        return Result<bool>.Ok(true);
    }

    public static string TooManyWrongPins(DateTime lockedUntilUtc, DateTime nowUtc, bool canScanInstead)
    {
        TimeSpan wait = lockedUntilUtc - nowUtc;
        string when = wait <= TimeSpan.FromSeconds(60)
            ? $"{Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))} seconds"
            : $"{(int)Math.Ceiling(wait.TotalMinutes)} minutes";

        return canScanInstead
            ? $"Too many wrong PINs. Try again in {when}, or scan the QR code with your phone."
            : $"Too many wrong PINs. Try again in {when}.";
    }
}
