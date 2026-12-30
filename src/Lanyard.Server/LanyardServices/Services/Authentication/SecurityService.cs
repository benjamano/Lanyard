using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Application.Services.Scheduling;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Training;
using Lanyard.Infrastructure.Models;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Onboarding;
using Lanyard.Application.Services.Training;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Lanyard.Infrastructure.Branding;
using QRCoder;
using System.Text;

namespace Lanyard.Application.Services.Authentication;

public class SecurityService : ISecurityService
{
    private readonly AuthenticationStateProvider _authStateProvider;
    private readonly ICurrentUserAccessor _currentUserAccessor;
    private readonly IDbContextFactory<ApplicationDbContext> _factory;
    private readonly UserManager<UserProfile> _userManager;
    private readonly ICourseAssignmentService _courseAssignmentService;
    private readonly ICourseService _courseService;
    private readonly ILogger<SecurityService> _logger;
    private readonly NavigationManager _navigationManager;
    private readonly IEmailService _emailService;
    private readonly ICompanyLocationService _companyLocationService;
    private readonly IOptions<EmailOptions> _emailOptions;
    private readonly IOnboardingService _onboardingService;
    private readonly ITenantContext? _tenant;
    private readonly IDemoGuard? _demoGuard;
    private readonly ITwoFactorPolicyService? _twoFactorPolicy;

    private async Task<bool> IsDemoSessionAsync() => _demoGuard is not null && await _demoGuard.IsDemoSessionAsync();

    public SecurityService(
        AuthenticationStateProvider authStateProvider,
        ICurrentUserAccessor currentUserAccessor,
        IDbContextFactory<ApplicationDbContext> factory,
        UserManager<UserProfile> userManager,
        ICourseAssignmentService courseAssignmentService,
        ICourseService courseService,
        ILogger<SecurityService> logger,
        NavigationManager navigationManager,
        IEmailService emailService,
        ICompanyLocationService companyLocationService,
        IOptions<EmailOptions> emailOptions,
        IOnboardingService onboardingService,
        ITenantContext? tenant = null,
        IDemoGuard? demoGuard = null,
        ITwoFactorPolicyService? twoFactorPolicy = null)
    {
        _tenant = tenant;
        _demoGuard = demoGuard;
        _twoFactorPolicy = twoFactorPolicy;
        _authStateProvider = authStateProvider;
        _currentUserAccessor = currentUserAccessor;
        _factory = factory;
        _userManager = userManager;
        _courseAssignmentService = courseAssignmentService;
        _courseService = courseService;
        _logger = logger;
        _navigationManager = navigationManager;
        _emailService = emailService;
        _companyLocationService = companyLocationService;
        _emailOptions = emailOptions;
        _onboardingService = onboardingService;
    }

    // Delegates to ICurrentUserAccessor so this and FileService can never disagree about
    // which claim identifies the user. Kept on ISecurityService because plenty of callers
    // already reach for it here.
    public Task<Result<string>> GetCurrentUserIdAsync()
    {
        return _currentUserAccessor.GetCurrentUserIdAsync();
    }

    public async Task<bool> IsUserLoggedIn()
    {
        AuthenticationState authState = await _authStateProvider.GetAuthenticationStateAsync();
        return authState.User?.Identity?.IsAuthenticated == true;
    }

    public async Task<bool> IsCurrentUserInRoleAsync(string role)
    {
        AuthenticationState authState = await _authStateProvider.GetAuthenticationStateAsync();
        return authState.User?.Identity?.IsAuthenticated == true && authState.User.IsInRole(role);
    }

    private async Task<bool> IsCurrentUserAdminOrManagerAsync() =>
        await IsCurrentUserInRoleAsync("Admin") || await IsCurrentUserInRoleAsync("Manager");

    // Users aren't company-owned rows (Identity and login need them all), so a user belongs to a
    // company through their location memberships and these checks keep one company's managers
    // away from another company's staff. Null means the caller may reach every user: system
    // callers, platform admins, and tests built without a tenant.
    private int? ManageableCompanyId => _tenant?.ManageableCompanyId;

    private async Task<bool> IsUserInManageableCompanyAsync(ApplicationDbContext ctx, string userId)
    {
        int? companyId = ManageableCompanyId;

        return companyId is null || await ctx.UserLocationMemberships
            .AsNoTracking()
            .TagWith("Whether the user belongs to a location in this company")
            .TagWithCallSite()
            .AnyAsync(m => m.UserId == userId && m.Location!.CompanyId == companyId);
    }

    private async Task<bool> IsUserInManageableCompanyAsync(string userId)
    {
        if (ManageableCompanyId is null)
        {
            return true;
        }

        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
        return await IsUserInManageableCompanyAsync(ctx, userId);
    }

    private IQueryable<UserProfile> UsersInManageableCompany(ApplicationDbContext ctx)
    {
        int? companyId = ManageableCompanyId;

        return companyId is null
            ? ctx.Users
            : ctx.Users.Where(u => ctx.UserLocationMemberships.Any(m => m.UserId == u.Id && m.Location!.CompanyId == companyId));
    }

    // Acting on someone else's account: must be an Admin/Manager of the same company, and only an
    // Admin may act on an Admin.
    private async Task<string?> GetManageUserErrorAsync(UserProfile target)
    {
        if (!await IsCurrentUserAdminOrManagerAsync())
        {
            return "You must be an administrator or manager to perform this action!";
        }

        if (!await IsUserInManageableCompanyAsync(target.Id))
        {
            return "User not found!";
        }

        if (!await IsCurrentUserInRoleAsync("Admin") && await _userManager.IsInRoleAsync(target, "Admin"))
        {
            return "Only an administrator can perform this action on an administrator account.";
        }

        return null;
    }

    // This service is scoped (one per circuit / request). The layout, nav menu, greeting card
    // and several pages each ask for the current user's profile during one page load, so the
    // row is remembered briefly per instance instead of being fetched again for each of them.
    // UpdateUserProfileAsync, password changes and 2FA changes clear it; the TTL covers changes
    // made from another session.
    private static readonly TimeSpan CurrentProfileCacheTtl = TimeSpan.FromMinutes(1);

    private static readonly string[] UserManagerOwnedProperties =
    [
        nameof(UserProfile.PasswordHash),
        nameof(UserProfile.SecurityStamp),
        nameof(UserProfile.ConcurrencyStamp),
        nameof(UserProfile.TwoFactorEnabled),
        nameof(UserProfile.LockoutEnd),
        nameof(UserProfile.LockoutEnabled),
        nameof(UserProfile.AccessFailedCount),
    ];
    private UserProfile? _cachedCurrentProfile;
    private string? _cachedCurrentProfileUserId;
    private DateTime _cachedCurrentProfileAtUtc;

    public async Task<Result<UserProfile>> GetCurrentUserProfileAsync()
    {
        try
        {
            Result<string> getResult = await GetCurrentUserIdAsync();

            if (!getResult.IsSuccess || getResult.Data == null)
            {
                return Result<UserProfile>.Fail("User ID is not available");
            }

            if (_cachedCurrentProfile is not null
                && _cachedCurrentProfileUserId == getResult.Data
                && DateTime.UtcNow - _cachedCurrentProfileAtUtc < CurrentProfileCacheTtl)
            {
                return Result<UserProfile>.Ok(_cachedCurrentProfile);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            UserProfile? user = await ctx.Users
                .AsNoTracking()
                .TagWith("User profile by id for the current-user lookup")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == getResult.Data);

            if (user is null)
            {
                return Result<UserProfile>.Fail("User not found");
            }

            _cachedCurrentProfile = user;
            _cachedCurrentProfileUserId = user.Id;
            _cachedCurrentProfileAtUtc = DateTime.UtcNow;

            return Result<UserProfile>.Ok(user);
        }
        catch (Exception ex)
        {
            return Result<UserProfile>.Fail(ex.Message);
        }
    }

    public async Task<Result<UserProfile>> GetUserByIdAsync(string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            UserProfile? user = await ctx.Users.AsNoTracking().TagWith("User profile by id, for viewing or editing one user").TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == userId);

            if (user is null
                || (userId != (await GetCurrentUserIdAsync()).Data && !await IsUserInManageableCompanyAsync(ctx, userId)))
            {
                return Result<UserProfile>.Fail("User not found.");
            }

            return Result<UserProfile>.Ok(user);
        }
        catch (Exception ex)
        {
            return Result<UserProfile>.Fail(ex.Message);
        }
    }

    public async Task<string?> GetCurrentUserName()
    {
        Result<UserProfile> getResult = await GetCurrentUserProfileAsync();

        if (!getResult.IsSuccess || getResult.Data is null)
        {
            return null;
        }

        UserProfile user = getResult.Data;

        if (!string.IsNullOrEmpty(user.FirstName) && !string.IsNullOrEmpty(user.LastName))
        {
            return $"{user.FirstName} {user.LastName}";
        }

        return user.Email ?? user.UserName;
    }

    public async Task<IEnumerable<UserProfile>> GetAllUsersAsync()
    {
        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
        return await UsersInManageableCompany(ctx).AsNoTracking().TagWith("All users in the manageable company, for the user list").TagWithCallSite().ToListAsync();
    }

    public async Task<Result<bool>> UpdateUserProfileAsync(UserProfile updatedUserProfile)
    {
        try
        {
            return await UpdateUserProfileCoreAsync(updatedUserProfile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update profile {UserId}", updatedUserProfile.Id);
            return Result<bool>.Fail($"Couldn't save the details: {ex.Message}");
        }
    }

    private async Task<Result<bool>> UpdateUserProfileCoreAsync(UserProfile updatedUserProfile)
    {
        using ApplicationDbContext ctx = _factory.CreateDbContext();

        UserProfile? userProfile = await ctx.Users.TagWith("User profile to update from the edit-profile form").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == updatedUserProfile.Id);
        if (userProfile is null)
        {
            return Result<bool>.Fail("That account no longer exists.");
        }

        // The demo's shared login accounts keep their seeded details for every visitor.
        if (DemoAccounts.LoginUserIds.Contains(userProfile.Id))
        {
            _logger.LogInformation("Not updating demo login account {UserId}", userProfile.Id);
            return Result<bool>.Fail("The demo's shared accounts can't be changed.");
        }

        if (userProfile.Id != (await GetCurrentUserIdAsync()).Data && await GetManageUserErrorAsync(userProfile) is string error)
        {
            _logger.LogWarning("Refused to update profile {UserId}: {Error}", userProfile.Id, error);
            return Result<bool>.Fail(error);
        }

        EntityEntry<UserProfile> entry = ctx.Entry(userProfile);
        entry.CurrentValues.SetValues(updatedUserProfile);

        // Sign-in and password reset look people up by the normalised address, which the caller's
        // copy still has from before the change.
        userProfile.NormalizedEmail = string.IsNullOrWhiteSpace(userProfile.Email) ? null : _userManager.NormalizeEmail(userProfile.Email);

        // Callers pass back a profile they loaded earlier (the cached current profile, or the one
        // UserEditor loaded when the page opened). Password and 2FA changes go through UserManager
        // in the meantime, so copying these columns from that snapshot would restore an old
        // password hash or switch 2FA back off. Only UserManager writes them.
        foreach (string property in UserManagerOwnedProperties)
        {
            entry.Property(property).CurrentValue = entry.Property(property).OriginalValue;
            entry.Property(property).IsModified = false;
        }

        await ctx.SaveChangesAsync();

        _cachedCurrentProfile = null;

        return Result<bool>.Ok(true);
    }

    public async Task<IEnumerable<UserProfile>> GetActiveUsersAsync()
    {
        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
        return await UsersInManageableCompany(ctx)
            .AsNoTracking()
            .TagWith("Users in the manageable company excluding the deleted-user placeholder")
            .TagWithCallSite()
            .Where(u => u.Id != ApplicationDbContext.SystemDeletedUserPlaceholderId)
            .ToListAsync();
    }

    private async Task<bool> AnyActiveUsersAsync()
    {
        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
        return await ctx.Users
            .TagWith("Whether any real user exists yet, for first-run setup")
            .TagWithCallSite()
            .AnyAsync(u => u.Id != ApplicationDbContext.SystemDeletedUserPlaceholderId);
    }

    public async Task<IEnumerable<UserProfile>> GetActiveUsersInLocationAsync(int locationId)
    {
        using ApplicationDbContext ctx = _factory.CreateDbContext();
        return await ctx.UserLocationMemberships
            .AsNoTracking()
            .TagWith("Users who are members of one location, for pickers and rosters")
            .TagWithCallSite()
            .Where(m => m.LocationId == locationId && m.User!.Id != ApplicationDbContext.SystemDeletedUserPlaceholderId)
            .Select(m => m.User!)
            .ToListAsync();
    }

    public async Task<Result<UserCreationResult>> CreateUserAsync(UserProfile user, List<int> locationIds,
        string? welcomeEmailSubjectOverride = null, string? welcomeEmailBodyHtmlOverride = null)
    {
        try
        {
            // An existence check, not a load of every user row (password hashes included).
            if (await AnyActiveUsersAsync())
            {
                // Once at least one account exists, only an Admin or Manager may create further
                // accounts - being merely logged in is not enough (any Staff-level account could
                // otherwise create new accounts, including admin ones, for itself).
                if (!await IsCurrentUserAdminOrManagerAsync())
                {
                    return Result<UserCreationResult>.Fail("You must be an administrator or manager to perform this action!");
                }
            }

            if (string.IsNullOrWhiteSpace(user.FirstName) || string.IsNullOrWhiteSpace(user.LastName))
            {
                return Result<UserCreationResult>.Fail("The new user's first and last names are required!");
            }

            if (string.IsNullOrWhiteSpace(user.Email) || !new EmailAddressAttribute().IsValid(user.Email))
            {
                return Result<UserCreationResult>.Fail("A valid email address is required to invite a new user.");
            }

            if (locationIds is null || locationIds.Count == 0)
            {
                return Result<UserCreationResult>.Fail("At least one location is required.");
            }

            // Checked before the account exists: the memberships below would each be refused for
            // another company's location, leaving an account nobody in this company can see.
            if (ManageableCompanyId is not null)
            {
                Result<List<Location>> manageableLocations = await _companyLocationService.GetLocationsAsync();

                if (!manageableLocations.IsSuccess
                    || !locationIds.All(id => manageableLocations.Data!.Any(l => l.Id == id)))
                {
                    return Result<UserCreationResult>.Fail("You do not have access to one or more of the selected locations.");
                }
            }

            string initial = user.FirstName.ToLowerInvariant()[..1];
            string surname = user.LastName.ToLowerInvariant();
            user.UserName = initial + surname;
            user.EmailConfirmed = true;
            user.InvitedDate = DateTime.UtcNow;

            // No password is set here — the invitee sets their own via the emailed link.
            IdentityResult result = await _userManager.CreateAsync(user);

            if (!result.Succeeded)
            {
                string errors = string.Join(", ", result.Errors.Select(e => e.Description));
                return Result<UserCreationResult>.Fail($"Failed to create user: {errors}");
            }

            foreach (int locationId in locationIds)
            {
                Result<bool> membershipResult = await _companyLocationService.AddUserToLocationAsync(user.Id, locationId);

                if (!membershipResult.IsSuccess)
                {
                    _logger.LogWarning("Failed to add newly created user {UserId} to location {LocationId}: {Error}", user.Id, locationId, membershipResult.Error);
                }
            }

            try
            {
                // Fetched unscoped (allLocations: true) because the admin creating this user may not
                // be in the same location as the new hire - this is just the candidate pool. Each
                // course is then checked below against the new user's own locationIds before assigning.
                Result<List<Course>> coursesResult = await _courseService.GetCoursesAsync(new LocationScope(true, null, null, null), allLocations: true);

                if (coursesResult.IsSuccess && coursesResult.Data is not null)
                {
                    List<Course> autoAssignCourses = coursesResult.Data.Where(x => x.AutoAssignOnUserCreation).ToList();

                    Result<List<Location>> locationsResult = autoAssignCourses.Count > 0
                        ? await _companyLocationService.GetLocationsAsync()
                        : Result<List<Location>>.Ok([]);

                    // A course only auto-assigns if it belongs to one of the new user's locations,
                    // or is shared and belongs to the same company as one of those locations -
                    // mirrors CourseAssignmentService.IsCourseInScope's non-admin rule.
                    // Only the new user's locations with Training switched on count, since staff
                    // elsewhere can't open My Training to take the courses.
                    HashSet<int> trainingLocationIds = [];

                    if (autoAssignCourses.Count > 0)
                    {
                        await using ApplicationDbContext featureCtx = await _factory.CreateDbContextAsync();

                        HashSet<int> enabled = await CompanyFeatureQueries.GetEnabledLocationIdsAsync(featureCtx, CompanyFeature.Training);
                        trainingLocationIds = [.. locationIds.Where(enabled.Contains)];
                    }

                    HashSet<int> trainingCompanyIds = locationsResult.IsSuccess && locationsResult.Data is not null
                        ? locationsResult.Data.Where(l => trainingLocationIds.Contains(l.Id)).Select(l => l.CompanyId).ToHashSet()
                        : [];

                    IEnumerable<Course> eligibleCourses = autoAssignCourses
                        .Where(x =>
                            (x.LocationId is not null && trainingLocationIds.Contains(x.LocationId.Value)) ||
                            (x.IsShared && x.Location is not null && trainingCompanyIds.Contains(x.Location.CompanyId)));

                    foreach (Course course in eligibleCourses)
                    {
                        // sendAssignedEmail: false - the user already gets a welcome/set-password
                        // email in this same flow; a second "training assigned" email would be noise.
                        Result<BulkAssignResult> assignResult = await _courseAssignmentService.AssignCourseToUsersAsync(course.Id, [user.Id], null, null, new LocationScope(true, null, null, null), sendAssignedEmail: false);

                        if (!assignResult.IsSuccess)
                        {
                            _logger.LogWarning("Failed to auto-assign course {CourseId} to new user {UserId}: {Error}", course.Id, user.Id, assignResult.Error);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Auto-assigning training courses must never block account creation -
                // a new hire needs their login regardless of whether their induction
                // course could be auto-assigned.
                _logger.LogWarning(ex, "Failed to auto-assign training courses to newly created user {UserId}", user.Id);
            }

            try
            {
                // First of the (possibly several) locations the new hire was just added to -
                // used only as a location-specific-override lookup key. TriggerOnboardingAsync
                // falls back to the company-wide configuration when no override exists for it.
                Result<bool> onboardingResult = await _onboardingService.TriggerOnboardingAsync(user.Id, locationIds.FirstOrDefault(), CancellationToken.None,
                    welcomeEmailSubjectOverride, welcomeEmailBodyHtmlOverride);

                if (!onboardingResult.IsSuccess)
                {
                    _logger.LogWarning("Failed to trigger onboarding automation for newly created user {UserId}: {Error}", user.Id, onboardingResult.Error);
                }
            }
            catch (Exception ex)
            {
                // Onboarding automation (welcome email + attachments) must never block account
                // creation - same reasoning as the course auto-assign block above.
                _logger.LogWarning(ex, "Failed to trigger onboarding automation for newly created user {UserId}", user.Id);
            }

            Result<bool> emailResult = await SendSetPasswordLinkEmailAsync(user);

            return Result<UserCreationResult>.Ok(
                emailResult.IsSuccess
                    ? new UserCreationResult(user, EmailSent: true)
                    : new UserCreationResult(user, EmailSent: false, EmailError: emailResult.Error));
        }
        catch (Exception ex)
        {
            return Result<UserCreationResult>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SendSetPasswordLinkAsync(string userId)
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (await IsDemoSessionAsync())
        {
            return Result<bool>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            if (!await IsCurrentUserAdminOrManagerAsync())
            {
                return Result<bool>.Fail("You must be an administrator or manager to perform this action!");
            }

            UserProfile? user = await _userManager.FindByIdAsync(userId);
            if (user is null)
            {
                return Result<bool>.Fail("User not found!");
            }

            if (await GetManageUserErrorAsync(user) is string manageError)
            {
                return Result<bool>.Fail(manageError);
            }

            user.InvitedDate = DateTime.UtcNow;
            Result<bool> emailResult = await SendSetPasswordLinkEmailAsync(user);
            if (!emailResult.IsSuccess)
            {
                return Result<bool>.Fail($"Failed to send email: {emailResult.Error}");
            }

            await _userManager.UpdateAsync(user);
            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetPasswordFromTokenAsync(string userId, string token, string newPassword)
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (DemoAccounts.LoginUserIds.Contains(userId))
        {
            return Result<bool>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            UserProfile? user = await _userManager.FindByIdAsync(userId);
            if (user is null)
            {
                return Result<bool>.Fail("This link is invalid or has expired.");
            }

            // No "already used" gate here by design: a successful ResetPasswordAsync rotates the
            // user's security stamp, which is baked into the token's own validation - so a given
            // token is inherently single-use regardless of PasswordSetDate. This is what lets the
            // same link mechanism serve both first-time invites and later admin-triggered password
            // resets for already-active accounts.
            IdentityResult result = await _userManager.ResetPasswordAsync(user, token, newPassword);
            if (!result.Succeeded)
            {
                bool isTokenError = result.Errors.Any(e => e.Code is "InvalidToken");
                string message = isTokenError
                    ? "This link is invalid or has expired. Ask an administrator to send you a new one."
                    : string.Join(", ", result.Errors.Select(e => e.Description));

                return Result<bool>.Fail(message);
            }

            user.PasswordSetDate = DateTime.UtcNow;
            await _userManager.UpdateAsync(user);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<string>> GetUsernameForSetPasswordAsync(string userId)
    {
        UserProfile? user = await _userManager.FindByIdAsync(userId);

        if (user is null || string.IsNullOrEmpty(user.UserName))
        {
            return Result<string>.Fail("This link is invalid or has expired.");
        }

        return Result<string>.Ok(user.UserName);
    }

    // Null when there's no page to take the address from (an AI agent's call) and none is set. The
    // request's own Host header isn't used instead: the caller chooses it, and the link holds a token.
    private string? GetEmailBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_emailOptions.Value.PublicBaseUrl))
        {
            return _emailOptions.Value.PublicBaseUrl.TrimEnd('/');
        }

        try
        {
            return _navigationManager.BaseUri.TrimEnd('/');
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<Result<bool>> SendSetPasswordLinkEmailAsync(UserProfile user)
    {
        // Both URLs below are consumed by a mail client on someone else's machine, so they must
        // be absolute and externally reachable. NavigationManager.BaseUri is the host of whatever
        // request happens to be running (localhost in dev, an internal hostname behind the proxy
        // in production) and is therefore wrong here - use the configured public base URL, the
        // same value CourseRecurrenceHostedService builds its email links from. BaseUri remains
        // the fallback only when PublicBaseUrl has not been configured at all.
        if (GetEmailBaseUrl() is not string baseUrl)
        {
            return Result<bool>.Fail("Lanyard's public address isn't set up, so this email can only be sent from the Users page.");
        }

        string token = await _userManager.GeneratePasswordResetTokenAsync(user);
        string setPasswordUrl = $"{baseUrl}/set-password?userId={Uri.EscapeDataString(user.Id)}&token={Uri.EscapeDataString(token)}";

        string? logoUrl = null;
        string accentColorHex = BrandConstants.PrimaryColorHex;
        string? locationName = null;

        Result<List<Location>> locationsResult = await _companyLocationService.GetLocationsForUserAsync(user.Id);

        // Known, accepted limitation: a user who belongs to locations across more than one company
        // gets an arbitrary company's branding here - GetLocationsForUserAsync orders by location
        // name, so locations[0] carries no precedence meaning. Invite emails are not worth a
        // "primary company" concept; the branding is cosmetic and the link itself is unaffected.
        // The same limitation now applies to the location name shown in the email body.
        if (locationsResult.IsSuccess && locationsResult.Data is { Count: > 0 } locations)
        {
            locationName = locations[0].GetDisplayName();

            if (locations[0].Company is Company company)
            {
                accentColorHex = BrandConstants.ResolveAccentColor(company.ThemeColorHex);

                if (company.LogoFileId is Guid logoFileId)
                {
                    // See MainLayout.ApplyBrandingAsync - the endpoint is cache-keyed by URL, so a
                    // logo replacement needs a new URL to guarantee a fresh fetch.
                    logoUrl = $"{baseUrl}/api/companies/{company.Id}/logo?v={logoFileId:N}";
                }
            }
        }

        return await _emailService.SendSetPasswordEmailAsync(user, setPasswordUrl, logoUrl, accentColorHex, locationName);
    }

    private async Task RestoreShiftsAsync(string userId, ScheduleRetention.Snapshot snapshot)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
            await ScheduleRetention.RestoreAsync(ctx, snapshot);
            await ctx.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Nothing more can be done automatically; make it loud so it can be put right by hand.
            _logger.LogError(ex, "Deleting user {UserId} failed and their {RowCount} rota/timesheet rows could not be restored", userId, snapshot.Count);
        }
    }

    public async Task<Result<bool>> DeleteUserAsync(string userId)
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (DemoAccounts.LoginUserIds.Contains(userId))
        {
            return Result<bool>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            if (!await IsCurrentUserAdminOrManagerAsync())
            {
                return Result<bool>.Fail("You must be an administrator or manager to perform this action!");
            }

            UserProfile? user = await _userManager.FindByIdAsync(userId);

            if (user is null)
            {
                return Result<bool>.Fail("User not found!");
            }

            if (await GetManageUserErrorAsync(user) is string manageError)
            {
                return Result<bool>.Fail(manageError);
            }

            // Shift and timesheet history outlive the account (docs/DATA_RETENTION.md), and both
            // UserId FKs are Restrict so the delete below would fail rather than cascade them away. Re-point it
            // to the placeholder account first and cancel anything still in the future. Identity
            // deletes the user on its own context, so this can't share a transaction with it -
            // instead a snapshot is kept and put back if the delete doesn't go through.
            ScheduleRetention.Snapshot shiftSnapshot;

            await using (ApplicationDbContext shiftCtx = await _factory.CreateDbContextAsync())
            {
                shiftSnapshot = await ScheduleRetention.DetachUserAsync(shiftCtx, userId, DateTime.UtcNow);
                await shiftCtx.SaveChangesAsync();
            }

            IdentityResult result;

            try
            {
                result = await _userManager.DeleteAsync(user);
            }
            catch
            {
                await RestoreShiftsAsync(userId, shiftSnapshot);
                throw;
            }

            if (!result.Succeeded)
            {
                await RestoreShiftsAsync(userId, shiftSnapshot);

                string errors = string.Join(", ", result.Errors.Select(e => e.Description));
                return Result<bool>.Fail($"Failed to delete user: {errors}");
            }

            try
            {
                Result<int> cleanupResult = await _courseAssignmentService.UnassignAllForUserAsync(userId);

                if (!cleanupResult.IsSuccess)
                {
                    _logger.LogWarning("Failed to clean up CourseAssignments for deleted user {UserId}: {Error}", userId, cleanupResult.Error);
                }
            }
            catch (Exception ex)
            {
                // The user is already deleted at this point — this is best-effort
                // cleanup of their now-orphaned CourseAssignments rows and must
                // never undo or fail the deletion that already succeeded.
                _logger.LogWarning(ex, "Failed to clean up CourseAssignments for deleted user {UserId}", userId);
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> UnlockUserAsync(string userId)
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (DemoAccounts.LoginUserIds.Contains(userId))
        {
            return Result<bool>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            if (!await IsCurrentUserAdminOrManagerAsync())
            {
                return Result<bool>.Fail("You must be an administrator or manager to perform this action!");
            }

            UserProfile? user = await FindSavedUserAsync(userId);

            if (user is null)
            {
                return Result<bool>.Fail("User not found!");
            }

            if (await GetManageUserErrorAsync(user) is string manageError)
            {
                return Result<bool>.Fail(manageError);
            }

            // Otherwise the lockout wouldn't limit wrong current passwords (see ChangePasswordAsync).
            if (user.Id == (await GetCurrentUserIdAsync()).Data)
            {
                string who = await IsCurrentUserInRoleAsync("Admin") ? "administrator" : "manager";
                return Result<bool>.Fail($"You can't unlock your own account. Ask another {who}, or wait 15 minutes.");
            }

            // Clearing LockoutEnd alone leaves AccessFailedCount non-zero, so the next single
            // failed attempt would re-trigger MaxFailedAccessAttempts immediately - reset both.
            IdentityResult result = await _userManager.SetLockoutEndDateAsync(user, null);

            if (!result.Succeeded)
            {
                string errors = string.Join(", ", result.Errors.Select(e => e.Description));
                return Result<bool>.Fail($"Failed to unlock user: {errors}");
            }

            IdentityResult resetResult = await _userManager.ResetAccessFailedCountAsync(user);

            if (!resetResult.Succeeded)
            {
                string errors = string.Join(", ", resetResult.Errors.Select(e => e.Description));
                return Result<bool>.Fail($"Failed to unlock user: {errors}");
            }

            _logger.LogInformation("User {UserId} was unlocked by {UnlockedByUserId}", user.Id, (await GetCurrentUserIdAsync()).Data);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public const string IncorrectCurrentPassword = "Your current password is incorrect";
    private const string AccountLocked = "Account temporarily locked due to repeated failed attempts. Try again later.";

    // Null when it's right, or when the account has no password yet. A wrong or missing one counts
    // as a failed sign-in, and a locked account is refused before its password is looked at.
    private async Task<string?> GetCurrentPasswordErrorAsync(UserProfile user, string? currentPassword)
    {
        if (!await _userManager.HasPasswordAsync(user))
        {
            return null;
        }

        if (await _userManager.IsLockedOutAsync(user))
        {
            return AccountLocked;
        }

        if (!string.IsNullOrEmpty(currentPassword) && await _userManager.CheckPasswordAsync(user, currentPassword))
        {
            await _userManager.ResetAccessFailedCountAsync(user);
            return null;
        }

        _logger.LogWarning("User {UserId} gave a wrong current password when changing their own password", user.Id);

        // Saving fails if something else changed the user since the reload. It still has to count.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if ((await _userManager.AccessFailedAsync(user)).Succeeded)
            {
                return await _userManager.IsLockedOutAsync(user) ? AccountLocked : IncorrectCurrentPassword;
            }

            if (!await ReloadTrackedUserAsync(user))
            {
                return "User not found!";
            }
        }

        _logger.LogWarning("Couldn't count a wrong current password for user {UserId}", user.Id);
        return IncorrectCurrentPassword;
    }

    // UserManager lives as long as the open page and FindByIdAsync hands back the copy it already
    // has, so a change made in another tab or session isn't seen and saving over it fails.
    private async Task<UserProfile?> FindSavedUserAsync(string userId)
    {
        UserProfile? user = await _userManager.FindByIdAsync(userId);

        return user is not null && await ReloadTrackedUserAsync(user) ? user : null;
    }

    // False when the user has been deleted.
    private async Task<bool> ReloadTrackedUserAsync(UserProfile user)
    {
        UserProfile? saved = await _userManager.Users
            .AsNoTracking()
            .TagWith("The user as saved now, before changing their password or unlocking them")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == user.Id);

        if (saved is null)
        {
            return false;
        }

        EntityEntry<UserProfile> entry = ((DbSet<UserProfile>)_userManager.Users).Entry(user);
        entry.OriginalValues.SetValues(saved);
        entry.CurrentValues.SetValues(saved);
        entry.State = EntityState.Unchanged;

        return true;
    }

    public async Task<Result<bool>> ChangePasswordAsync(string userId, string newPassword, string? currentPassword = null)
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (await IsDemoSessionAsync())
        {
            return Result<bool>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            if (!await IsUserLoggedIn())
            {
                return Result<bool>.Fail("You need to be signed in to do this.");
            }

            UserProfile? user = await FindSavedUserAsync(userId);

            if (user is null)
            {
                return Result<bool>.Fail("User not found!");
            }

            // Anyone may change their own password, with the current one; someone else's only as their manager.
            string? error = user.Id == (await GetCurrentUserIdAsync()).Data
                ? await GetCurrentPasswordErrorAsync(user, currentPassword)
                : await GetManageUserErrorAsync(user);

            if (error is not null)
            {
                return Result<bool>.Fail(error);
            }

            string resetToken = await _userManager.GeneratePasswordResetTokenAsync(user);
            IdentityResult result = await _userManager.ResetPasswordAsync(user, resetToken, newPassword);
            _cachedCurrentProfile = null;

            if (!result.Succeeded)
            {
                string errors = string.Join(", ", result.Errors.Select(e => e.Description));
                return Result<bool>.Fail($"Failed to change password: {errors}");
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<TwoFactorStatusDto>> GetTwoFactorStatusAsync()
    {
        try
        {
            UserProfile? user = await GetCurrentUserForTwoFactorAsync();

            if (user is null)
            {
                return Result<TwoFactorStatusDto>.Fail("User not found");
            }

            bool isEnabled = await _userManager.GetTwoFactorEnabledAsync(user);
            bool hasAuthenticator = !string.IsNullOrEmpty(await _userManager.GetAuthenticatorKeyAsync(user));
            int recoveryCodesRemaining = await _userManager.CountRecoveryCodesAsync(user);

            return Result<TwoFactorStatusDto>.Ok(new TwoFactorStatusDto
            {
                IsEnabled = isEnabled,
                HasAuthenticator = isEnabled && hasAuthenticator,
                RecoveryCodesRemaining = recoveryCodesRemaining,
                IsRequiredByCompany = await IsTwoFactorRequiredForCurrentUserAsync()
            });
        }
        catch (Exception ex)
        {
            return Result<TwoFactorStatusDto>.Fail(ex.Message);
        }
    }

    public async Task<Result<AuthenticatorEnrollmentDto>> BeginAuthenticatorEnrollmentAsync()
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (await IsDemoSessionAsync())
        {
            return Result<AuthenticatorEnrollmentDto>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            UserProfile? user = await GetCurrentUserForTwoFactorAsync();

            if (user is null)
            {
                return Result<AuthenticatorEnrollmentDto>.Fail("User not found");
            }

            await _userManager.ResetAuthenticatorKeyAsync(user);
            string? key = await _userManager.GetAuthenticatorKeyAsync(user);

            if (string.IsNullOrEmpty(key))
            {
                return Result<AuthenticatorEnrollmentDto>.Fail("Failed to generate an authenticator key.");
            }

            string accountName = user.Email ?? user.UserName ?? user.Id;
            string authenticatorUri = BuildAuthenticatorUri(accountName, key);

            return Result<AuthenticatorEnrollmentDto>.Ok(new AuthenticatorEnrollmentDto
            {
                SharedKey = FormatKeyForDisplay(key),
                AuthenticatorUri = authenticatorUri,
                QrCodeDataUri = BuildQrCodeDataUri(authenticatorUri)
            });
        }
        catch (Exception ex)
        {
            return Result<AuthenticatorEnrollmentDto>.Fail(ex.Message);
        }
    }

    public async Task<Result<List<string>>> ConfirmAuthenticatorEnrollmentAsync(string code)
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (await IsDemoSessionAsync())
        {
            return Result<List<string>>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            UserProfile? user = await GetCurrentUserForTwoFactorAsync();

            if (user is null)
            {
                return Result<List<string>>.Fail("User not found");
            }

            bool isValid = await _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code);

            if (!isValid)
            {
                return Result<List<string>>.Fail("Invalid verification code.");
            }

            await _userManager.SetTwoFactorEnabledAsync(user, true);
            IEnumerable<string> recoveryCodes = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8) ?? [];

            _logger.LogInformation("User {UserId} enabled two-factor authentication via authenticator app", user.Id);

            return Result<List<string>>.Ok(recoveryCodes.ToList());
        }
        catch (Exception ex)
        {
            return Result<List<string>>.Fail(ex.Message);
        }
    }

    public async Task<Result<List<string>>> EnableEmailTwoFactorAsync()
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (await IsDemoSessionAsync())
        {
            return Result<List<string>>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            UserProfile? user = await GetCurrentUserForTwoFactorAsync();

            if (user is null)
            {
                return Result<List<string>>.Fail("User not found");
            }

            if (string.IsNullOrWhiteSpace(user.Email))
            {
                return Result<List<string>>.Fail("You need an email address on your account before enabling email codes.");
            }

            await _userManager.SetTwoFactorEnabledAsync(user, true);

            int remaining = await _userManager.CountRecoveryCodesAsync(user);
            List<string> recoveryCodes = [];

            if (remaining == 0)
            {
                IEnumerable<string> codes = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8) ?? [];
                recoveryCodes = codes.ToList();
            }

            _logger.LogInformation("User {UserId} enabled two-factor authentication via email codes", user.Id);

            return Result<List<string>>.Ok(recoveryCodes);
        }
        catch (Exception ex)
        {
            return Result<List<string>>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> DisableTwoFactorAsync(string currentPassword)
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (await IsDemoSessionAsync())
        {
            return Result<bool>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            UserProfile? user = await GetCurrentUserForTwoFactorAsync();

            if (user is null)
            {
                return Result<bool>.Fail("User not found");
            }

            if (await IsTwoFactorRequiredForCurrentUserAsync())
            {
                return Result<bool>.Fail("Your company requires two-factor authentication, so it can't be turned off.");
            }

            if (!await _userManager.CheckPasswordAsync(user, currentPassword))
            {
                return Result<bool>.Fail("Incorrect password.");
            }

            await _userManager.SetTwoFactorEnabledAsync(user, false);

            _logger.LogInformation("User {UserId} disabled two-factor authentication", user.Id);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<List<string>>> RegenerateRecoveryCodesAsync()
    {
        // Everyone shares the demo accounts, so nothing that could lock the next visitor out.
        if (await IsDemoSessionAsync())
        {
            return Result<List<string>>.Fail(DemoGuard.NotInDemoMessage);
        }

        try
        {
            UserProfile? user = await GetCurrentUserForTwoFactorAsync();

            if (user is null)
            {
                return Result<List<string>>.Fail("User not found");
            }

            if (!await _userManager.GetTwoFactorEnabledAsync(user))
            {
                return Result<List<string>>.Fail("Two-factor authentication is not enabled.");
            }

            IEnumerable<string> codes = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8) ?? [];

            return Result<List<string>>.Ok(codes.ToList());
        }
        catch (Exception ex)
        {
            return Result<List<string>>.Fail(ex.Message);
        }
    }

    private async Task<bool> IsTwoFactorRequiredForCurrentUserAsync()
    {
        if (_twoFactorPolicy is null)
        {
            return false;
        }

        Result<bool> required = await _twoFactorPolicy.IsRequiredForCurrentUserAsync();
        return required.IsSuccess && required.Data;
    }

    // UserManager.SetTwoFactorEnabledAsync/GenerateNewTwoFactorRecoveryCodesAsync/etc. attach the
    // passed-in entity to UserManager's own tracked DbContext. GetCurrentUserProfileAsync resolves
    // the user through a separate context (via IDbContextFactory), so passing that entity into the
    // UserManager here would throw an EF "already tracked" conflict - resolve via FindByIdAsync
    // instead so the entity belongs to the same context UserManager will mutate it through.
    private async Task<UserProfile?> GetCurrentUserForTwoFactorAsync()
    {
        // Every 2FA change comes through here; drop the cached profile so nothing reuses the
        // pre-change TwoFactorEnabled/SecurityStamp.
        _cachedCurrentProfile = null;

        Result<string> idResult = await GetCurrentUserIdAsync();

        if (!idResult.IsSuccess || idResult.Data is null)
        {
            return null;
        }

        return await _userManager.FindByIdAsync(idResult.Data);
    }

    private static string BuildAuthenticatorUri(string accountName, string unformattedKey)
    {
        const string issuer = "Lanyard";

        return string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "otpauth://totp/{0}:{1}?secret={2}&issuer={0}&digits=6",
            Uri.EscapeDataString(issuer),
            Uri.EscapeDataString(accountName),
            unformattedKey);
    }

    private static string BuildQrCodeDataUri(string authenticatorUri) =>
        Lanyard.Application.Services.Common.QrCodeDataUri.Create(authenticatorUri);

    private static string FormatKeyForDisplay(string key)
    {
        StringBuilder sb = new();

        for (int i = 0; i < key.Length; i += 4)
        {
            sb.Append(key.AsSpan(i, Math.Min(4, key.Length - i)));
            sb.Append(' ');
        }

        return sb.ToString().TrimEnd().ToUpperInvariant();
    }
}
