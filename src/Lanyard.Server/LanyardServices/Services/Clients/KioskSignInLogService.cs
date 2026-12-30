using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

public class KioskSignInLogService(
    IKioskSessionService sessions,
    ISystemDbContextFactory systemFactory,
    IDbContextFactory<ApplicationDbContext> factory,
    ITenantContext tenant,
    ISecurityService security,
    TimeProvider timeProvider,
    ILogger<KioskSignInLogService> logger) : IKioskSignInLogService
{
    public const int MaxTake = 200;

    private static readonly TimeSpan MergeWithin = TimeSpan.FromMinutes(5);

    private const string NotAllowed = "Only an Admin can see who signed in on a kiosk.";
    private const string NotFound = "Couldn't find this kiosk.";

    public async Task RecordAsync(KioskScreenKey screen, int companyId, Guid? signInId, string what, bool merge = false)
    {
        try
        {
            DateTime now = timeProvider.GetUtcNow().UtcDateTime;
            string said = what.Length > KioskActivity.WhatMaxLength ? $"{what[..(KioskActivity.WhatMaxLength - 1)]}…" : what;

            // The kiosk's page has no company of its own.
            await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync();

            if (merge)
            {
                KioskActivity? last = await ctx.KioskActivities
                    .AsNoTracking()
                    .TagWith("The last thing done on a kiosk screen, so the same again isn't written twice")
                    .TagWithCallSite()
                    .Where(x => x.ClientId == screen.ClientId && x.DisplayIndex == screen.DisplayIndex)
                    .OrderByDescending(x => x.AtUtc)
                    .FirstOrDefaultAsync();

                if (last is not null && last.What == said && last.KioskSignInId == signInId && now - last.AtUtc < MergeWithin)
                {
                    return;
                }
            }

            ctx.KioskActivities.Add(new KioskActivity
            {
                Id = Guid.NewGuid(), CompanyId = companyId, ClientId = screen.ClientId, DisplayIndex = screen.DisplayIndex, KioskSignInId = signInId, What = said, AtUtc = now
            });

            await ctx.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record what was done on kiosk {ClientId} screen {DisplayIndex}", screen.ClientId, screen.DisplayIndex);
        }
    }

    public async Task<Result<KioskSignInLog>> GetAsync(Guid clientId, int take = 10, DateTime? atOrBeforeUtc = null)
    {
        try
        {
            if (!await IsAdminAsync())
            {
                return Result<KioskSignInLog>.Fail(NotAllowed);
            }

            take = Math.Clamp(take, 1, MaxTake);

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            if (!await IsOwnKioskAsync(ctx, clientId))
            {
                return Result<KioskSignInLog>.Fail(NotFound);
            }

            DateTime until = atOrBeforeUtc ?? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);

            // One more than asked for of each, which is enough to know there is more.
            List<KioskSignIn> started = await ctx.KioskSignIns
                .AsNoTracking()
                .TagWith("A kiosk's latest sign-ins, for its Sign-in page")
                .TagWithCallSite()
                .Include(x => x.User)
                .Where(x => x.ClientId == clientId && x.StartedAtUtc <= until)
                .OrderByDescending(x => x.StartedAtUtc)
                .Take(take + 1)
                .ToListAsync();

            List<KioskSignIn> ended = await ctx.KioskSignIns
                .AsNoTracking()
                .TagWith("A kiosk's latest sign-outs, for its Sign-in page")
                .TagWithCallSite()
                .Include(x => x.User)
                .Where(x => x.ClientId == clientId && x.EndedAtUtc != null && x.EndedAtUtc <= until)
                .OrderByDescending(x => x.EndedAtUtc)
                .Take(take + 1)
                .ToListAsync();

            List<KioskActivity> done = await ctx.KioskActivities
                .AsNoTracking()
                .TagWith("What was done on a kiosk lately, for its Sign-in page")
                .TagWithCallSite()
                .Include(x => x.KioskSignIn)
                .ThenInclude(x => x!.User)
                .Where(x => x.ClientId == clientId && x.AtUtc <= until)
                .OrderByDescending(x => x.AtUtc)
                .Take(take + 1)
                .ToListAsync();

            // At the same moment, somebody signs in, then does things, then signs out. Taking over from
            // somebody signs them out first.
            int EndOrder(KioskSignIn ending) => started.Any(x => x.Id != ending.Id && x.StartedAtUtc == ending.EndedAtUtc) ? -1 : 2;

            List<KioskLogEntry> recent =
            [
                .. ended.Select(x => (Order: EndOrder(x), Entry: new KioskLogEntry($"out-{x.Id}", x.EndedAtUtc!.Value, x.DisplayIndex, RotaNames.Public(x.User), HowEnded(x.EndReason))))
                    .Concat(done.Select(x => (Order: 1, Entry: new KioskLogEntry($"did-{x.Id}", x.AtUtc, x.DisplayIndex, x.KioskSignInId is null ? null : RotaNames.Public(x.KioskSignIn?.User), x.What))))
                    .Concat(started.Select(x => (Order: 0, Entry: new KioskLogEntry($"in-{x.Id}", x.StartedAtUtc, x.DisplayIndex, RotaNames.Public(x.User), x.Method == KioskSignInMethod.Qr ? "Signed in with QR code" : "Signed in with PIN"))))
                    .OrderByDescending(x => x.Entry.AtUtc)
                    .ThenByDescending(x => x.Order)
                    .Select(x => x.Entry)
            ];

            return Result<KioskSignInLog>.Ok(new KioskSignInLog(sessions.OnKiosk(clientId), [.. recent.Take(take)], recent.Count > take));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load who signed in on kiosk {ClientId}", clientId);
            return Result<KioskSignInLog>.Fail("Couldn't load who signed in on this kiosk.");
        }
    }

    public async Task<Result<bool>> SignOutAsync(Guid clientId, Guid signInId)
    {
        try
        {
            if (!await IsAdminAsync())
            {
                return Result<bool>.Fail(NotAllowed);
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            if (!await IsOwnKioskAsync(ctx, clientId))
            {
                return Result<bool>.Fail(NotFound);
            }

            await sessions.SignOutByAdminAsync(clientId, signInId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to sign somebody out of kiosk {ClientId}", clientId);
            return Result<bool>.Fail("Couldn't sign them out. Try again.");
        }
    }

    // No signed-in user runs as the system, which reaches every company's kiosks.
    private async Task<bool> IsAdminAsync() => !tenant.IsSystem && tenant.CompanyId is not null && await security.IsCurrentUserInRoleAsync("Admin");

    private static Task<bool> IsOwnKioskAsync(ApplicationDbContext ctx, Guid clientId) => ctx.Clients
        .AsNoTracking()
        .TagWith("Whether a kiosk is one of the Admin's own company's")
        .TagWithCallSite()
        .AnyAsync(x => x.Id == clientId);

    private static string HowEnded(KioskSignInEndReason? reason) => reason switch
    {
        KioskSignInEndReason.NotUsed => "Signed out, not used",
        KioskSignInEndReason.SomebodyElseSignedIn => "Signed out, somebody else signed in",
        KioskSignInEndReason.SignedInOnAnotherKiosk => "Signed out, signed in on another kiosk",
        KioskSignInEndReason.ClockedOut => "Signed out, clocked out",
        KioskSignInEndReason.ConnectionLost => "Signed out, connection lost",
        KioskSignInEndReason.ServerRestarted => "Signed out, Lanyard restarted",
        KioskSignInEndReason.TimeLimit => "Signed out after 12 hours",
        KioskSignInEndReason.AccountChanged => "Signed out, account changed",
        KioskSignInEndReason.KioskChanged => "Signed out, kiosk settings changed",
        KioskSignInEndReason.SignedOutByAdmin => "Signed out by an Admin",
        _ => "Signed out"
    };
}
