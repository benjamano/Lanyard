using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services;

/// <summary>Which screens and shows of a kiosk are only for staff who have signed in on it.</summary>
internal static class KioskSignInRows
{
    /// <summary>
    /// Whether staff sign in on the screen a command for this display ends up on. A kiosk plays on its
    /// first screen when it doesn't have the one asked for, so that is the screen that counts.
    /// </summary>
    public static async Task<bool> OnScreenAsync(ApplicationDbContext ctx, Guid clientId, int displayIndex, CancellationToken cancellationToken = default)
    {
        List<int> displays = await ctx.ClientProjectionSettings
            .AsNoTracking()
            .TagWith("Displays of a kiosk that staff sign in on, before a command for one of its screens")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && x.IsActive && x.SignInMode != KioskSignInMode.Off && x.Client!.SignInEnabled)
            .Select(x => x.DisplayIndex)
            .ToListAsync(cancellationToken);

        if (displays.Count == 0)
        {
            return false;
        }

        List<int> screens = await ctx.ClientAvailableScreens
            .AsNoTracking()
            .TagWith("The screens a kiosk last reported, to tell which one a display number means")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && x.IsActive)
            .Select(x => x.Index)
            .ToListAsync(cancellationToken);

        int Screen(int display) => display < 0 || (screens.Count > 0 && display > screens.Max()) ? 0 : display;

        return displays.Any(x => Screen(x) == Screen(displayIndex));
    }

    /// <summary>
    /// Whether this show is one staff sign in to see, asked for somewhere it isn't set up: on another
    /// screen, on another kiosk, or on its own screen after it was removed. Without this, changing the
    /// display number in a copied kiosk address would show it to anybody.
    /// </summary>
    public static async Task<bool> OnlyBehindSignInAsync(ApplicationDbContext ctx, Guid clientId, int displayIndex, Guid showId, bool isTemporary, CancellationToken cancellationToken = default)
    {
        bool behindSignIn = await ctx.ClientProjectionSettings
            .AsNoTracking()
            .TagWith("Whether a show is on a screen staff sign in on")
            .TagWithCallSite()
            // A removed one still counts on its own kiosk, unless the show is being played there on purpose.
            .AnyAsync(x => x.ProjectionProgramId == showId && x.SignInMode != KioskSignInMode.Off && x.Client!.SignInEnabled
                && (x.IsActive || (x.ClientId == clientId && !isTemporary)), cancellationToken);

        return behindSignIn && !await ctx.ClientProjectionSettings
            .AsNoTracking()
            .TagWith("Whether a show is also set up on this screen without sign-in")
            .TagWithCallSite()
            .AnyAsync(x => x.ClientId == clientId && x.DisplayIndex == displayIndex && x.ProjectionProgramId == showId && x.IsActive
                && x.SignInMode == KioskSignInMode.Off, cancellationToken);
    }
}
