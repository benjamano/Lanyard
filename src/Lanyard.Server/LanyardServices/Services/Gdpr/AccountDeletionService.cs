using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Gdpr;

// "Delete my account", which the App Store and Google Play require apps to offer. Lanyard accounts
// belong to the employer (rotas, timesheets and training records hang off them), so the person
// asks and an Admin at their company confirms: approving runs the existing GDPR erase, declining
// clears the request. Nothing is erased until an Admin approves.
//
// A request raises a company-wide operations alert (only Admins see those); Users lists pending
// requests as well, so they're seen even where operations alerts are switched off.
public interface IAccountDeletionService
{
    // The signed-in person asks for their own account to be deleted. Ok(when it was asked).
    Task<Result<DateTime>> RequestAsync();

    // The signed-in person changes their mind.
    Task<Result<bool>> CancelAsync();

    // Admins only, for someone in their company: clears the request without erasing.
    Task<Result<bool>> DeclineAsync(string userId);

    // Admins only, for someone in their company: erases the account (IGdprService).
    Task<Result<bool>> ApproveAsync(string userId);
}

public class AccountDeletionService(
    IDbContextFactory<ApplicationDbContext> factory,
    ISecurityService securityService,
    ITenantContext tenant,
    IGdprService gdprService,
    IOperationsAlertWriter alertWriter,
    TimeProvider timeProvider,
    ILogger<AccountDeletionService> logger) : IAccountDeletionService
{
    public static string AlertKey(string userId) => $"account-deletion:{userId}";

    public async Task<Result<DateTime>> RequestAsync()
    {
        try
        {
            Result<string> current = await securityService.GetCurrentUserIdAsync();

            if (!current.IsSuccess || string.IsNullOrEmpty(current.Data))
            {
                return Result<DateTime>.Fail("You need to be signed in.");
            }

            string userId = current.Data;

            // Demo accounts may ask too, so App Review can see the feature work. Nothing can come of
            // it: the GDPR erase refuses the demo sign-in accounts, and the demo resets every night.

            // The signed-in session's company (an Admin signed in without a location still has one).
            if (tenant.CompanyId is not int companyId)
            {
                return Result<DateTime>.Fail("Couldn't work out which company your account belongs to.");
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            UserProfile? user = await ctx.Users.TagWith("The user asking for their account to be deleted, to record the request date").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == userId);

            if (user is null)
            {
                return Result<DateTime>.Fail("Your account wasn't found.");
            }

            // Asking twice keeps the first date: it's how long the request has been waiting.
            user.AccountDeletionRequestedUtc ??= timeProvider.GetUtcNow().UtcDateTime;
            await ctx.SaveChangesAsync();

            Result<OperationsAlertRaiseOutcome> raised = await alertWriter.RaiseAsync(new OperationsAlertRaise(
                companyId,
                null,
                OperationsAlertType.AccountDeletionRequested,
                OperationsAlertSeverity.Warning,
                AlertKey(userId),
                $"{user.GetName()} has asked for their account to be deleted",
                "Approve it on their account page to erase their personal data and delete the account, or decline it.",
                $"/manage/users/{userId}",
                SubjectUserId: userId,
                NotifyTopic: NotificationTopic.AccountDeletionRequested));

            if (!raised.IsSuccess)
            {
                // The request is saved and shows on Users regardless.
                logger.LogWarning("Couldn't raise the account deletion alert for {UserId}: {Error}", userId, raised.Error);
            }

            logger.LogInformation("Account deletion requested by {UserId}", userId);

            return Result<DateTime>.Ok(user.AccountDeletionRequestedUtc.Value);
        }
        catch (Exception ex)
        {
            return Result<DateTime>.Fail($"Couldn't send your request: {ex.Message}");
        }
    }

    public async Task<Result<bool>> CancelAsync()
    {
        try
        {
            Result<string> current = await securityService.GetCurrentUserIdAsync();

            if (!current.IsSuccess || string.IsNullOrEmpty(current.Data))
            {
                return Result<bool>.Fail("You need to be signed in.");
            }

            return await ClearAsync(current.Data, "Cancelled by the person who asked");
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Couldn't cancel your request: {ex.Message}");
        }
    }

    public async Task<Result<bool>> DeclineAsync(string userId)
    {
        try
        {
            Result<bool> allowed = await CheckAdminForAsync(userId);

            return allowed.IsSuccess ? await ClearAsync(userId, "Declined") : allowed;
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Couldn't decline the request: {ex.Message}");
        }
    }

    public async Task<Result<bool>> ApproveAsync(string userId)
    {
        try
        {
            Result<bool> allowed = await CheckAdminForAsync(userId);

            if (!allowed.IsSuccess)
            {
                return allowed;
            }

            // Another Admin has to approve: an Admin erasing themselves could leave the company with
            // nobody to manage it.
            if ((await securityService.GetCurrentUserIdAsync()).Data == userId)
            {
                return Result<bool>.Fail("Another administrator has to approve your own request.");
            }

            int? companyId = tenant.CompanyId;

            // The erase checks the Admin role and the company again, and deletes the account.
            Result<bool> erased = await gdprService.EraseUserDataAsync(userId);

            if (!erased.IsSuccess)
            {
                return erased;
            }

            if (companyId is int id)
            {
                await alertWriter.ResolveAsync(id, AlertKey(userId), "Approved: the account was erased");
            }

            logger.LogInformation("Account deletion for {UserId} approved and erased", userId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Couldn't delete the account: {ex.Message}");
        }
    }

    // An Admin, and the person is in their company (GetUserByIdAsync refuses anyone else).
    private async Task<Result<bool>> CheckAdminForAsync(string userId)
    {
        if (!await securityService.IsCurrentUserInRoleAsync("Admin"))
        {
            return Result<bool>.Fail("Only an administrator can do this.");
        }

        if (!(await securityService.GetUserByIdAsync(userId)).IsSuccess)
        {
            return Result<bool>.Fail("User not found.");
        }

        return Result<bool>.Ok(true);
    }

    private async Task<Result<bool>> ClearAsync(string userId, string note)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
        UserProfile? user = await ctx.Users.TagWith("The user whose account deletion request is being cleared").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == userId);

        if (user is null)
        {
            return Result<bool>.Fail("User not found.");
        }

        user.AccountDeletionRequestedUtc = null;
        await ctx.SaveChangesAsync();

        if (tenant.CompanyId is int companyId)
        {
            Result<bool> resolved = await alertWriter.ResolveAsync(companyId, AlertKey(userId), note);

            if (!resolved.IsSuccess)
            {
                logger.LogWarning("Couldn't resolve the account deletion alert for {UserId}: {Error}", userId, resolved.Error);
            }
        }

        logger.LogInformation("Account deletion request for {UserId} cleared: {Note}", userId, note);

        return Result<bool>.Ok(true);
    }
}
