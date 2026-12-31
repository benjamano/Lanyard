using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Application.Services.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentPeopleToolsTests : AgentStaffTestBase
{
    private Task<string?> HashAsync(string userId) => ReadAsync(userId, x => x.PasswordHash);

    private async Task<string?> ReadAsync(string userId, Func<UserProfile, string?> read)
    {
        string? value = null;
        await WithDbAsync(async (ctx, _) => value = await ctx.Users.AsNoTracking().Where(x => x.Id == userId).SingleOrDefaultAsync() is { } user ? read(user) : null);

        return value;
    }

    [TestMethod]
    public async Task Manager_CannotTouchAnAdminOrGiveAdmin()
    {
        (string managerId, McpClient manager) = await ManagerAsync();
        await using McpClient _1 = manager;
        string adminId = await AddUserAsync("boss", "Admin");
        string staffId = await AddUserAsync("ordinary", "Staff");
        string? hash = await HashAsync(adminId);

        await RefusalAsync(manager, "lanyard_people_set_role", new { userId = staffId, role = "Admin", assigned = true });
        await RefusalAsync(manager, "lanyard_people_set_role", new { userId = managerId, role = "Admin", assigned = true });
        await RefusalAsync(manager, "lanyard_people_set_role", new { userId = adminId, role = "Admin", assigned = false });
        await RefusalAsync(manager, "lanyard_people_set_role", new { userId = managerId, role = "PlatformAdmin", assigned = true });
        await RefusalAsync(manager, "lanyard_people_set_password", new { userId = adminId, newPassword = "Stolen-Pw1!" });
        await RefusalAsync(manager, "lanyard_people_send_password_link", new { userId = adminId });
        await RefusalAsync(manager, "lanyard_people_unlock", new { userId = adminId });
        await RefusalAsync(manager, "lanyard_people_update", new { userId = adminId, firstName = "Changed" });
        await RefusalAsync(manager, "lanyard_people_delete", new { userId = adminId });
        await RefusalAsync(manager, "lanyard_people_erase", new { userId = staffId });
        await RefusalAsync(manager, "lanyard_people_decide_deletion", new { userId = staffId, approve = true });
        await RefusalAsync(manager, "lanyard_people_set_location", new { userId = staffId, locationId = Wisbech, member = true });
        await RefusalAsync(manager, "lanyard_roles_add", new { name = "Extra" });
        await RefusalAsync(manager, "lanyard_people_list", new { wholeCompany = true });

        Assert.AreEqual(hash, await HashAsync(adminId));
        Assert.AreEqual("boss", await ReadAsync(adminId, x => x.FirstName));
        await WithDbAsync(async (_, users) =>
        {
            Assert.IsFalse(await users.IsInRoleAsync((await users.FindByIdAsync(staffId))!, "Admin"));
            Assert.IsFalse(await users.IsInRoleAsync((await users.FindByIdAsync(managerId))!, "Admin"));
            Assert.IsTrue(await users.IsInRoleAsync((await users.FindByIdAsync(adminId))!, "Admin"));
        });
    }

    // As the notice on the Users page, which covers every location for a Manager too.
    [TestMethod]
    public async Task DeletionRequests_ComeFromTheWholeCompany()
    {
        (_, McpClient manager) = await ManagerAsync();
        await using McpClient _1 = manager;
        OtherCompany other = await AddOtherCompanyAsync();
        string wisbech = await AddWisbechStaffAsync();
        await WithDbAsync(async (ctx, _) =>
        {
            foreach (UserProfile person in await ctx.Users.Where(x => x.Id == wisbech || x.Id == other.UserId).ToListAsync())
            {
                person.AccountDeletionRequestedUtc = DateTime.UtcNow;
            }

            await ctx.SaveChangesAsync();
        });

        JsonElement asked = Items(await CallAsync(manager, "lanyard_people_list", new { askedForDeletion = true })).Single();
        Assert.AreEqual(wisbech, Value(asked, "userId"));
    }

    [TestMethod]
    public async Task PeopleSomewhereElse_AreRefused()
    {
        (_, McpClient manager) = await ManagerAsync();
        (_, McpClient admin) = await AdminAsync();
        await using McpClient _1 = manager, _2 = admin;
        OtherCompany other = await AddOtherCompanyAsync();
        string wisbech = await AddWisbechStaffAsync();
        string? hash = await HashAsync(other.UserId);

        foreach ((McpClient client, string userId) in new[] { (admin, other.UserId), (manager, other.UserId), (manager, wisbech) })
        {
            await RefusalAsync(client, "lanyard_people_get", new { userId });
            await RefusalAsync(client, "lanyard_people_update", new { userId, firstName = "Changed" });
            await RefusalAsync(client, "lanyard_people_set_role", new { userId, role = "Manager", assigned = true });
            await RefusalAsync(client, "lanyard_people_set_password", new { userId, newPassword = "Stolen-Pw1!" });
            await RefusalAsync(client, "lanyard_people_send_password_link", new { userId });
            await RefusalAsync(client, "lanyard_people_delete", new { userId });
        }

        await RefusalAsync(admin, "lanyard_people_erase", new { userId = other.UserId });
        await RefusalAsync(admin, "lanyard_people_set_location", new { userId = other.UserId, locationId = Ipswich, member = true });
        await RefusalAsync(admin, "lanyard_people_list", new { locationId = other.LocationId });
        await RefusalAsync(admin, "lanyard_people_add", new { firstName = "New", lastName = "Person", email = "new@example.com", locationIds = new[] { other.LocationId } });
        Assert.IsFalse(Items(await CallAsync(admin, "lanyard_people_list", new { wholeCompany = true })).Any(x => Value(x, "userId") == other.UserId));
        Assert.AreEqual(hash, await HashAsync(other.UserId));
    }

    [TestMethod]
    public async Task Manager_AddsAndChangesPeople_WithoutSeeingSecrets()
    {
        (string managerId, McpClient manager) = await ManagerAsync();
        await using McpClient _1 = manager;

        JsonElement added = await CallAsync(manager, "lanyard_people_add", new { firstName = "Jo", lastName = "Bloggs", email = "jo@example.com", locationIds = new[] { Ipswich } });
        string userId = Value(added, "userId")!;
        StringAssert.DoesNotMatch(added.ToString(), new System.Text.RegularExpressions.Regex("token|https?://", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

        await CallAsync(manager, "lanyard_people_update", new { userId, phoneNumber = "01234 567890" });
        JsonElement changed = await CallAsync(manager, "lanyard_people_update", new { userId, lastName = "Smith" });
        Assert.AreEqual("Jo", Value(changed, "firstName"));
        Assert.AreEqual("Smith", Value(changed, "lastName"));
        Assert.AreEqual("01234 567890", Value(changed, "phoneNumber"));
        Assert.AreEqual("InvitePending", Value(changed, "status"));

        await CallAsync(manager, "lanyard_people_set_role", new { userId, role = "Staff", assigned = true });
        CollectionAssert.Contains(Items(await CallAsync(manager, "lanyard_people_get", new { userId }), "roles").Select(x => x.GetString()).ToList(), "Staff");
        await CallAsync(manager, "lanyard_people_set_password", new { userId, newPassword = "Chosen-Pw1!" });
        string hash = (await HashAsync(userId))!;
        Assert.IsFalse((await CallAsync(manager, "lanyard_people_get", new { userId })).ToString().Contains(hash, StringComparison.Ordinal));

        string? ownHash = await HashAsync(managerId);
        await RefusalAsync(manager, "lanyard_people_set_password", new { userId = managerId, newPassword = "Chosen-Pw1!" });
        Assert.AreEqual(ownHash, await HashAsync(managerId));
        await RefusalAsync(manager, "lanyard_people_delete", new { userId = managerId });
        await CallAsync(manager, "lanyard_people_delete", new { userId });
        Assert.IsNull(await HashAsync(userId));
    }

    [TestMethod]
    public async Task Admin_AnswersDeletionRequests_ButNeverTheirOwn()
    {
        (string adminId, McpClient admin) = await AdminAsync();
        (string staffId, McpClient staff) = await StaffAsync();
        await using McpClient _1 = admin, _2 = staff;

        await RefusalAsync(admin, "lanyard_people_decide_deletion", new { userId = staffId, approve = true });
        await RefusalAsync(admin, "lanyard_people_erase", new { userId = adminId });

        await CallAsync(staff, "lanyard_my_account_request_deletion", new { requested = true });
        Assert.AreEqual(1, Items(await CallAsync(admin, "lanyard_people_list", new { askedForDeletion = true })).Length);
        await CallAsync(admin, "lanyard_people_decide_deletion", new { userId = staffId, approve = false });
        Assert.IsNull(Value(await CallAsync(staff, "lanyard_my_account_get"), "askedForDeletionOn"));

        await CallAsync(admin, "lanyard_my_account_request_deletion", new { requested = true });
        await RefusalAsync(admin, "lanyard_people_decide_deletion", new { userId = adminId, approve = true });

        await CallAsync(admin, "lanyard_people_set_location", new { userId = staffId, locationId = Wisbech, member = true });
        Assert.AreEqual(1, Items(await CallAsync(admin, "lanyard_people_set_location", new { userId = staffId, locationId = Ipswich, member = false })).Length);
    }

    [TestMethod]
    public async Task Staff_ChangeTheirOwnAccountOnly()
    {
        (string staffId, McpClient staff) = await StaffAsync();
        await using McpClient _1 = staff;
        string? hash = await HashAsync(staffId);

        await AssertNotOfferedAsync(staff, "lanyard_people_list", "lanyard_people_get", "lanyard_people_set_role", "lanyard_people_set_password", "lanyard_roles_list",
            "lanyard_staff_documents_list", "lanyard_two_factor_policy_get", "lanyard_companies_list", "lanyard_today_get");
        await RefusalAsync(staff, "lanyard_people_set_role", new { userId = staffId, role = "Manager", assigned = true });

        JsonElement account = await CallAsync(staff, "lanyard_my_account_update", new { lastName = "Newname", twentyFourHourClock = false, seasonalThemes = false });
        Assert.AreEqual("agentstaff", Value(account, "firstName"));
        Assert.AreEqual("Newname", Value(account, "lastName"));
        Assert.AreEqual("False", Value(account, "twentyFourHourClock"));
        Assert.AreEqual("False", Value(account, "seasonalThemes"));
        await RefusalAsync(staff, "lanyard_my_account_update", new { firstName = " " });
        Assert.AreEqual(hash, await HashAsync(staffId));
    }

    [TestMethod]
    public async Task Documents_AreUploadedOpenedAndRemoved_OnlyForPeopleTheManagerLooksAfter()
    {
        await SetFeatureAsync(CompanyFeature.Onboarding, Ipswich, true);
        (_, McpClient manager) = await ManagerAsync();
        await using McpClient _1 = manager;
        string staffId = await AddUserAsync("ordinary", "Staff");
        string wisbech = await AddWisbechStaffAsync();
        string content = Convert.ToBase64String("%PDF-1.4 certificate"u8.ToArray());

        Guid typeId = (await CallAsync(manager, "lanyard_staff_document_types_add", new { name = "First aid", needsExpiryDate = true })).GetProperty("id").GetGuid();
        await RefusalAsync(manager, "lanyard_staff_documents_add", new { userId = staffId, typeId, fileName = "aid.pdf", contentBase64 = content });
        await RefusalAsync(manager, "lanyard_staff_documents_add", new { userId = wisbech, typeId, fileName = "aid.pdf", contentBase64 = content, expiresOn = "2030-01-31", remindOn = "2030-01-01" });
        await RefusalAsync(manager, "lanyard_staff_documents_list", new { userId = wisbech });
        await RefusalAsync(manager, "lanyard_staff_documents_add", new { userId = staffId, typeId, fileName = "aid.pdf", contentBase64 = "not base64!", expiresOn = "2030-01-31", remindOn = "2030-01-01" });

        JsonElement added = await CallAsync(manager, "lanyard_staff_documents_add", new
        {
            userId = staffId, typeId, fileName = "aid.pdf", contentBase64 = content, expiresOn = "2030-01-31", remindOn = "2030-01-01"
        });
        Guid documentId = added.GetProperty("id").GetGuid();
        Assert.AreEqual("2030-01-31", Value(added, "expiresOn"));
        Assert.AreEqual(content, Value(await CallAsync(manager, "lanyard_staff_documents_open", new { userId = staffId, documentId }), "contentBase64"));
        await CallAsync(manager, "lanyard_staff_documents_remove", new { userId = staffId, documentId });
        Assert.AreEqual(0, Items(await CallAsync(manager, "lanyard_staff_documents_list", new { userId = staffId })).Length);
    }
}
