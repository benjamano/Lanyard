using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentTrainingToolsTests : AgentWorkTestBase
{
    [TestInitialize]
    public Task Setup() => TurnOnAsync(CompanyFeature.Training);

    [TestMethod]
    public async Task Manager_WritesAndAssignsACourse_AndItsQuizAnswersArentShownToWhoeverTakesIt()
    {
        (_, McpClient manager) = await SignInAsync("trainmanager", "Manager");
        await using McpClient _m = manager;
        (string staffId, McpClient staff) = await SignInAsync("trainstaff", "Staff");
        await using McpClient _s = staff;

        Guid course = Id((await CallAsync(manager, "lanyard_courses_add", new { name = "Fire safety" })).GetProperty("course"));
        await CallAsync(manager, "lanyard_courses_save_section", new { courseId = course, title = "Exits", bodyHtml = "<p>Use the <b>nearest</b> one.</p>" });
        await CallAsync(manager, "lanyard_courses_save_question", new
        {
            courseId = course, question = "Which exit?", options = new object[] { new { text = "The nearest", correct = true }, new { text = "The front", correct = false } }
        });
        await CallAsync(manager, "lanyard_training_assign", new { courseId = course, userIds = new[] { staffId }, dueDate = "2027-02-01" });

        JsonElement mine = Items(await CallAsync(staff, "lanyard_training_mine"), "courses").Single();
        Guid assignment = Id(mine, "assignmentId");
        string content = (await CallAsync(staff, "lanyard_training_read_my_course", new { assignmentId = assignment })).GetRawText();
        StringAssert.Contains(content, "nearest");
        Assert.IsFalse(content.Contains("Which exit?") || content.Contains("The front"), "The quiz is for the person to do.");

        await WithDbAsync(async (ctx, _) =>
        {
            CourseAssignment stored = await ctx.CourseAssignments.SingleAsync();
            Assert.IsNull(stored.StartedDate, "Reading a course through an agent isn't doing it.");
            Assert.IsNull(stored.CompletedDate);
        });

        await RefusalAsync(manager, "lanyard_training_read_my_course", new { assignmentId = assignment });
        await CallAsync(manager, "lanyard_training_unassign", new { courseId = course, assignmentId = assignment });
        await WithDbAsync(async (ctx, _) => Assert.IsFalse(await ctx.CourseAssignments.AnyAsync(x => x.IsActive)));
    }

    [TestMethod]
    public async Task Staff_CantManageCourses_AndOnlyPeopleAndCoursesOnThePageCanBeUsed()
    {
        (int company, int location) = await AddOtherCompanyAsync();
        Course theirs = new() { Name = "Theirs", CompanyId = company, LocationId = location, IsShared = true, IsActive = true };
        Course wisbech = new() { Name = "Wisbech only", CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, LocationId = Wisbech, IsActive = true };
        CourseAssignment wisbechAssignment = new() { CourseId = wisbech.Id, UserId = await AddUserAsync("trainwisbech", "Staff"), LocationId = Wisbech, IsActive = true };
        string stranger = await AddUserAsync("trainstranger", "Staff");

        await WithDbAsync(async (ctx, _) =>
        {
            wisbechAssignment.Course = wisbech;
            ctx.AddRange(theirs, wisbechAssignment);
            ctx.UserLocationMemberships.RemoveRange(ctx.UserLocationMemberships.Where(x => x.UserId == stranger || x.UserId == wisbechAssignment.UserId));
            ctx.UserLocationMemberships.AddRange(new() { UserId = stranger, LocationId = location }, new() { UserId = wisbechAssignment.UserId, LocationId = Wisbech });
            await ctx.SaveChangesAsync();
        });

        (_, McpClient staff) = await SignInAsync("trainstaff", "Staff");
        await using McpClient _s = staff;
        await AssertNoToolsAsync(staff, "lanyard_courses_add", "lanyard_training_assign", "lanyard_training_report", "lanyard_compliance_summary");
        await RefusalAsync(staff, "lanyard_courses_add", new { name = "Mine" });

        (_, McpClient manager) = await SignInAsync("trainmanager", "Manager");
        await using McpClient _m = manager;
        Guid course = Id((await CallAsync(manager, "lanyard_courses_add", new { name = "Ours" })).GetProperty("course"));
        await RefusalAsync(manager, "lanyard_training_assign", new { courseId = course, userIds = new[] { stranger } });
        await RefusalAsync(manager, "lanyard_courses_get", new { courseId = theirs.Id });
        await RefusalAsync(manager, "lanyard_courses_update", new { courseId = wisbech.Id, name = "Taken" });

        // Neither by naming the right course nor by naming one of their own.
        await RefusalAsync(manager, "lanyard_training_unassign", new { courseId = wisbech.Id, assignmentId = wisbechAssignment.Id });
        await RefusalAsync(manager, "lanyard_training_set_due_date", new { courseId = course, assignmentId = wisbechAssignment.Id, dueDate = "2027-02-01" });

        (_, McpClient admin) = await SignInAsync("trainadmin", "Admin");
        await using McpClient _a = admin;
        await RefusalAsync(admin, "lanyard_training_assign", new { courseId = course, userIds = new[] { stranger } });
        await RefusalAsync(admin, "lanyard_courses_delete", new { courseId = theirs.Id });
    }
}
