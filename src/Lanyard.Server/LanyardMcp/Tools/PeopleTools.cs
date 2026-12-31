using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Lanyard.Application.Services.ApplicationRoles;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Gdpr;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Notifications;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PersonSummary(string UserId, string Name, string? UserName, string? Email, string Status, string? AskedForDeletionOn);

public record PersonDetails(
    string UserId, string? FirstName, string? LastName, string? UserName, string? Email, string? PhoneNumber, string Status, string? AskedForDeletionOn,
    List<LocationInfo> Locations, List<string> Roles);

public record PersonAdded(string UserId, string? UserName, bool EmailSent, string? EmailProblem);

public record PersonReadiness(string UserId, string Name, bool InvitePending, int PhonesWithTheApp, int PhonesWithNotifications, bool HasPasskey, string? LastUsedTheApp);

public record RoleInfo(string Id, string Name);

// The Users pages, staff set-up and roles. Services decide who may change whom (only an Admin
// can change an Admin); what only the pages check is checked here. A UserProfile holds password
// and security columns, so one is never returned.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class PeopleTools(
    ISecurityService security, ICompanyLocationService companyLocations, IStaffReadinessService readiness, IGdprService gdpr, IAccountDeletionService deletion,
    IApplicationRolesService roles, AgentCaller caller, TimeProvider timeProvider)
{
    private const string PersonHelp = "From lanyard_people_list.";

    [McpServerTool(Name = "lanyard_people_list", Title = "People", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The people at a location, with their user ids and whether they have set a password or are locked out.")]
    public async Task<List<PersonSummary>> ListAsync(
        [Description("Leave out for your current location.")] int? locationId = null,
        [Description("Admins only: everyone in the company.")] bool wholeCompany = false,
        [Description("Only people who have asked for their account to be deleted, from the whole company.")] bool askedForDeletion = false)
    {
        if (wholeCompany && !(await caller.GetScopeAsync()).IsAdmin)
        {
            throw new McpException("Only an Admin can list the whole company.");
        }

        // The Users page shows Managers these from every location too.
        IEnumerable<UserProfile> people = wholeCompany || (askedForDeletion && locationId is null)
            ? await security.GetActiveUsersAsync()
            : await security.GetActiveUsersInLocationAsync(await caller.ResolveLocationAsync(locationId));

        return [.. people.Where(x => !askedForDeletion || x.AccountDeletionRequestedUtc is not null).OrderBy(x => x.GetName())
            .Select(x => new PersonSummary(x.Id, x.GetName(), x.UserName, x.Email, Status(x), ToolFormat.OptionalDate(x.AccountDeletionRequestedUtc)))];
    }

    [McpServerTool(Name = "lanyard_people_get", Title = "One person", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One person's details, locations and roles.")]
    public async Task<PersonDetails> GetAsync([Description(PersonHelp)] string userId)
    {
        await caller.RequirePersonAsync(userId);

        return await DescribeAsync(userId);
    }

    [McpServerTool(Name = "lanyard_people_add", Title = "Add someone", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds someone and emails them a link to set their password. Ask for the welcome email if your user wants to change it for this person.")]
    public async Task<PersonAdded> AddAsync(
        string firstName, string lastName, string email,
        [Description("Where they'll work, from lanyard_locations_list. At least one.")] int[] locationIds,
        [Description("Leave out for the usual subject.")] string? welcomeEmailSubject = null,
        [Description("Leave out for the usual message.")] string? welcomeEmailHtml = null)
    {
        int companyId = await caller.GetCompanyIdAsync();
        HashSet<int> allowed = [.. AgentCaller.Unwrap(await companyLocations.GetLocationsAsync(companyId)).Select(x => x.Id)];

        if (locationIds.Any(x => !allowed.Contains(x)))
        {
            throw new McpException("There is no such location. Call lanyard_locations_list.");
        }

        UserCreationResult created = AgentCaller.Unwrap(await security.CreateUserAsync(
            new UserProfile { FirstName = firstName.Trim(), LastName = lastName.Trim(), Email = email.Trim() },
            [.. locationIds.Distinct()], ToolFormat.Text(welcomeEmailSubject, null), ToolFormat.Text(welcomeEmailHtml, null)));

        return new PersonAdded(created.User.Id, created.User.UserName, created.EmailSent, created.EmailError);
    }

    [McpServerTool(Name = "lanyard_people_update", Title = "Change someone's details", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes someone's name or phone number. Only what you pass is changed.")]
    public async Task<PersonDetails> UpdateAsync(
        [Description(PersonHelp)] string userId,
        string? firstName = null,
        string? lastName = null,
        [Description("An empty string removes it.")] string? phoneNumber = null)
    {
        await caller.RequirePersonAsync(userId);
        UserProfile person = AgentCaller.Unwrap(await security.GetUserByIdAsync(userId));
        person.FirstName = Required(firstName, person.FirstName, nameof(firstName));
        person.LastName = Required(lastName, person.LastName, nameof(lastName));
        person.PhoneNumber = ToolFormat.Text(phoneNumber, person.PhoneNumber);

        if (phoneNumber is not null && person.PhoneNumber is not null && !new PhoneAttribute().IsValid(person.PhoneNumber))
        {
            throw new McpException("phoneNumber must be a phone number.");
        }

        AgentCaller.Unwrap(await security.UpdateUserProfileAsync(person));

        return await DescribeAsync(userId);
    }

    [McpServerTool(Name = "lanyard_people_unlock", Title = "Unlock someone's account", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lets someone else sign in again after too many wrong passwords. It can't unlock your own user's account.")]
    public async Task<bool> UnlockAsync([Description(PersonHelp)] string userId)
    {
        await caller.RequirePersonAsync(userId);

        return AgentCaller.Unwrap(await security.UnlockUserAsync(userId));
    }

    [McpServerTool(Name = "lanyard_people_send_password_link", Title = "Email a password link", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Emails someone a link to set a new password. You don't get to see the link.")]
    public async Task<bool> SendPasswordLinkAsync([Description(PersonHelp)] string userId)
    {
        await caller.RequirePersonAsync(userId);

        return AgentCaller.Unwrap(await security.SendSetPasswordLinkAsync(userId));
    }

    [McpServerTool(Name = "lanyard_people_set_password", Title = "Set someone's password", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets a new password for someone else. lanyard_people_send_password_link is better: only they know the password then.")]
    public async Task<bool> SetPasswordAsync([Description(PersonHelp)] string userId, [Description("At least 6 characters.")] string newPassword)
    {
        await RequireSomeoneElseAsync(userId, "You can't change your own password here. Do it on your account page.");

        if (newPassword.Length < 6)
        {
            throw new McpException("The password must be at least 6 characters.");
        }

        return AgentCaller.Unwrap(await security.ChangePasswordAsync(userId, newPassword));
    }

    [McpServerTool(Name = "lanyard_people_delete", Title = "Delete someone's account", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes someone's account. This can't be undone, so check with your user first.")]
    public async Task<bool> DeleteAsync([Description(PersonHelp)] string userId)
    {
        await RequireSomeoneElseAsync(userId, "You can't delete your own account here.");

        return AgentCaller.Unwrap(await security.DeleteUserAsync(userId));
    }

    [McpServerTool(Name = "lanyard_people_erase", Title = "Erase someone's personal data", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes someone's account and erases their personal data, as a GDPR request asks for. This can't be undone, so check with your user first.")]
    [Authorize(Roles = "Admin")]
    public async Task<bool> EraseAsync([Description(PersonHelp)] string userId)
    {
        await RequireSomeoneElseAsync(userId, "You can't erase your own account here.");

        return AgentCaller.Unwrap(await gdpr.EraseUserDataAsync(userId));
    }

    [McpServerTool(Name = "lanyard_people_decide_deletion", Title = "Answer an account deletion request", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Answers someone who asked for their account to be deleted. Approving erases their account and data, which can't be undone, so check with your user first. Declining keeps the account.")]
    [Authorize(Roles = "Admin")]
    public async Task<bool> DecideDeletionAsync([Description(PersonHelp)] string userId, bool approve)
    {
        await RequireSomeoneElseAsync(userId, "Another Admin has to answer your own request.");

        // Only a request that's still open, as the buttons are only there for one. Approving erases.
        if (AgentCaller.Unwrap(await security.GetUserByIdAsync(userId)).AccountDeletionRequestedUtc is null)
        {
            throw new McpException("That person hasn't asked for their account to be deleted.");
        }

        return AgentCaller.Unwrap(approve ? await deletion.ApproveAsync(userId) : await deletion.DeclineAsync(userId));
    }

    [McpServerTool(Name = "lanyard_people_set_up_list", Title = "Who has set up the app", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Who has accepted their invite, installed the app and turned on notifications.")]
    public async Task<List<PersonReadiness>> ReadinessAsync() =>
        [.. AgentCaller.Unwrap(await readiness.GetAsync(await caller.GetScopeAsync()))
            .Select(x => new PersonReadiness(x.UserId, x.Name, x.InvitePending, x.InstalledDevices, x.PushDevices, x.HasPasskey, ToolFormat.OptionalDate(x.LastAppUseUtc)))];

    [McpServerTool(Name = "lanyard_people_set_location", Title = "Add or remove someone at a location", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds someone to a location or removes them from it. Returns the locations they're at now.")]
    [Authorize(Roles = "Admin")]
    public async Task<List<LocationInfo>> SetLocationAsync(
        [Description("From lanyard_people_list.")] string userId, int locationId, [Description("false removes them.")] bool member)
    {
        // The page's list, which also has people who aren't at any location yet.
        if ((await security.GetAllUsersAsync()).All(x => x.Id != userId))
        {
            throw new McpException("There is no such person. Call lanyard_people_list.");
        }

        int location = await caller.ResolveLocationAsync(locationId);
        AgentCaller.Unwrap(member
            ? await companyLocations.AddUserToLocationAsync(userId, location)
            : await companyLocations.RemoveUserFromLocationAsync(userId, location));

        return await LocationsOfAsync(userId);
    }

    [McpServerTool(Name = "lanyard_roles_list", Title = "Roles", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The roles people can be given.")]
    public async Task<List<RoleInfo>> RolesAsync() =>
        [.. AgentCaller.Unwrap(await roles.GetAllApplicationRolesAsync()).OrderBy(x => x.Name).Select(x => new RoleInfo(x.Id, x.Name!))];

    [McpServerTool(Name = "lanyard_roles_people", Title = "Who has a role", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The people you look after who have a role.")]
    public async Task<List<PersonSummary>> RolePeopleAsync([Description("A name from lanyard_roles_list.")] string role)
    {
        LocationScope scope = await caller.GetScopeAsync();
        HashSet<string>? mine = scope.IsAdmin
            ? null
            : [.. (await security.GetActiveUsersInLocationAsync(await caller.ResolveLocationAsync(null))).Select(x => x.Id)];

        return [.. AgentCaller.Unwrap(await roles.GetUsersInRoleAsync((await FindRoleAsync(role)).Id))
            .Where(x => mine is null || mine.Contains(x.Id)).OrderBy(x => x.GetName())
            .Select(x => new PersonSummary(x.Id, x.GetName(), x.UserName, x.Email, Status(x), ToolFormat.OptionalDate(x.AccountDeletionRequestedUtc)))];
    }

    [McpServerTool(Name = "lanyard_people_set_role", Title = "Give or remove a role", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Gives someone a role or takes it away. Only an Admin can give or remove Admin.")]
    public async Task<List<string>> SetRoleAsync(
        [Description(PersonHelp)] string userId, [Description("A name from lanyard_roles_list.")] string role, [Description("false removes it.")] bool assigned)
    {
        await caller.RequirePersonAsync(userId);
        ApplicationRole found = await FindRoleAsync(role);
        List<string> current = AgentCaller.Unwrap(await roles.GetUserRoleNamesAsync(userId));

        if (current.Contains(found.Name!) != assigned)
        {
            AgentCaller.Unwrap(assigned ? await roles.AssignRoleToUserAsync(userId, found.Id) : await roles.RemoveRoleFromUserAsync(userId, found.Id));
        }

        return [.. AgentCaller.Unwrap(await roles.GetUserRoleNamesAsync(userId)).Order()];
    }

    // Roles belong to every company, so only a platform admin changes the list.
    [McpServerTool(Name = "lanyard_roles_archived", Title = "Deleted roles", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deleted roles that can be restored.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<List<RoleInfo>> InactiveRolesAsync() =>
        [.. AgentCaller.Unwrap(await roles.GetInactiveApplicationRolesAsync()).OrderBy(x => x.Name).Select(x => new RoleInfo(x.Id, x.Name!))];

    [McpServerTool(Name = "lanyard_roles_add", Title = "Add a role", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a role for every company. A role only opens pages that check for its name.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<bool> AddRoleAsync(string name) => string.IsNullOrWhiteSpace(name)
        ? throw new McpException("Give the role a name.")
        : AgentCaller.Unwrap(await roles.CreateNewRoleAsync(name.Trim()));

    [McpServerTool(Name = "lanyard_roles_delete", Title = "Delete a role", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a role in every company and takes it from everyone who has it. Restoring it doesn't give it back to them, so check with your user first.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<bool> DeleteRoleAsync(string roleId)
    {
        AgentCaller.Unwrap(await roles.DeleteRoleAsync(roleId));

        return true;
    }

    [McpServerTool(Name = "lanyard_roles_restore", Title = "Restore a role", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Brings back a deleted role. Nobody has it until they're given it again.")]
    [Authorize(Roles = LanyardRoles.PlatformAdmin)]
    public async Task<bool> RestoreRoleAsync([Description("From lanyard_roles_archived.")] string roleId) =>
        AgentCaller.Unwrap(await roles.RestoreRoleAsync(roleId));

    // Looked up in the list the page offers, which leaves PlatformAdmin out for everyone else.
    private async Task<ApplicationRole> FindRoleAsync(string role) =>
        AgentCaller.Unwrap(await roles.GetAllApplicationRolesAsync()).FirstOrDefault(x => string.Equals(x.Name, role.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException("There is no such role. Call lanyard_roles_list.");

    private async Task RequireSomeoneElseAsync(string userId, string refusal)
    {
        if (userId == await caller.GetUserIdAsync())
        {
            throw new McpException(refusal);
        }

        await caller.RequirePersonAsync(userId);
    }

    private async Task<PersonDetails> DescribeAsync(string userId)
    {
        UserProfile x = AgentCaller.Unwrap(await security.GetUserByIdAsync(userId));

        return new PersonDetails(x.Id, x.FirstName, x.LastName, x.UserName, x.Email, x.PhoneNumber, Status(x), ToolFormat.OptionalDate(x.AccountDeletionRequestedUtc),
            await LocationsOfAsync(userId),
            [.. AgentCaller.Unwrap(await roles.GetUserRoleNamesAsync(userId)).Order()]);
    }

    private async Task<List<LocationInfo>> LocationsOfAsync(string userId)
    {
        int companyId = await caller.GetCompanyIdAsync();

        return [.. AgentCaller.Unwrap(await companyLocations.GetLocationsForUserAsync(userId)).Where(x => x.CompanyId == companyId).Select(x => new LocationInfo(x.Id, x.Name))];
    }

    private string Status(UserProfile x) =>
        x.LockoutEnabled && x.LockoutEnd > timeProvider.GetUtcNow() ? "Locked" : x.PasswordSetDate is null ? "InvitePending" : "Active";

    internal static string? Required(string? value, string? current, string name) =>
        value is null ? current : string.IsNullOrWhiteSpace(value) ? throw new McpException($"{name} can't be empty.") : value.Trim();
}
