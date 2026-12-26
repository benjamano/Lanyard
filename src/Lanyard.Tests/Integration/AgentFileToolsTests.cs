using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentFileToolsTests : AgentWorkTestBase
{
    [TestMethod]
    public async Task FileManager_UploadsSharesAndBinsAFile_AndStaffSeeOnlyWhatsShared()
    {
        (_, McpClient keeper) = await SignInAsync("filekeeper", "Staff", "CanManageFiles");
        await using McpClient _k = keeper;
        (_, McpClient staff) = await SignInAsync("filestaff", "Staff");
        await using McpClient _s = staff;

        Guid folder = Id(await CallAsync(keeper, "lanyard_files_create_folder", new { name = "Rules" }));
        Guid file = Id(await CallAsync(keeper, "lanyard_files_upload", new { fileName = "rules.txt", text = "No running", folderId = folder }));

        await RefusalAsync(staff, "lanyard_files_read", new { fileId = file });
        await RefusalAsync(staff, "lanyard_files_list", new { folderId = folder });
        await AssertNoToolsAsync(staff, "lanyard_files_upload", "lanyard_files_delete", "lanyard_files_set_shared", "lanyard_files_bin");
        await RefusalAsync(staff, "lanyard_files_delete", new { fileIds = new[] { file } });

        await CallAsync(keeper, "lanyard_files_set_shared", new { folderId = folder, shared = true });
        ModelContextProtocol.Protocol.CallToolResult read = await CallRawAsync(staff, "lanyard_files_read", new { fileId = file });
        Assert.AreNotEqual(true, read.IsError, Text(read));
        StringAssert.Contains(JsonSerializer.Serialize(read.Content), "No running");

        await CallAsync(keeper, "lanyard_files_delete", new { fileIds = new[] { file } });
        await RefusalAsync(staff, "lanyard_files_read", new { fileId = file });
        Assert.AreEqual(file, Id(Items(await CallAsync(keeper, "lanyard_files_bin"), "items").Single()));
        await CallAsync(keeper, "lanyard_files_used_by", new { fileIds = new[] { file } });
        await RefusalAsync(keeper, "lanyard_files_used_by", new { folderIds = new[] { Guid.NewGuid() } });
        await CallAsync(keeper, "lanyard_files_restore", new { fileIds = new[] { file } });
        await CallRawAsync(staff, "lanyard_files_read", new { fileId = file });
        await CallAsync(keeper, "lanyard_files_delete", new { fileIds = new[] { file } });
        await CallAsync(keeper, "lanyard_files_delete_forever", new { fileIds = new[] { file } });
    }

    [TestMethod]
    public async Task OtherCompaniesFiles_AndPrivateStaffDocuments_AreRefused()
    {
        (int company, _) = await AddOtherCompanyAsync();
        FileMetadata theirs = new() { FileName = "theirs.txt", FilePath = "theirs.txt", CompanyId = company, IsActive = true };
        FileMetadata passport = new() { FileName = "passport.txt", FilePath = "passport.txt", CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, IsActive = true, IsRestricted = true };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.AddRange(theirs, passport);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient admin) = await SignInAsync("fileadmin", "Admin");
        await using McpClient _a = admin;

        foreach (Guid id in new[] { theirs.Id, passport.Id })
        {
            await RefusalAsync(admin, "lanyard_files_read", new { fileId = id });
            await RefusalAsync(admin, "lanyard_files_rename", new { fileId = id, name = "taken.txt" });
        }

        string list = (await CallAsync(admin, "lanyard_files_list", new { search = "t" })).GetRawText();
        Assert.IsFalse(list.Contains("theirs.txt") || list.Contains("passport.txt"), list);
    }
}
