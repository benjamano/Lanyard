using System.ComponentModel;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Branding;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PositionInfo(Guid Id, string Name, string? Description, int Colour, bool Archived, List<string> RequiredTraining);

public record RequiredCourse(Guid CourseId, string? Name, bool Archived);

public record PositionTraining(Guid PositionId, List<RequiredCourse> Courses, int Holders, int UpToDate, string? CountedAtLocation);

public record TrainingAssigned(List<string> Courses, int AlreadyOnIt, int CouldNotAssign);

public record HeldPosition(Guid PositionId, string? Name, bool Primary);

public record StaffPositionsSaved(List<HeldPosition> Positions, TrainingAssigned Training);

public record StaffPositionSummary(string UserId, string Name, List<HeldPosition> Positions, bool OwnContract, int OwnAllowances, bool UnderEighteen);

public record StaffAtLocation(int LocationId, List<StaffPositionSummary> Staff);

public record BulkPositionsResult(int PeopleChanged, TrainingAssigned Training);

public record UnderEighteenRecord(string UserId, string? DateOfBirth, string? Turns18, string? SchoolLeavingDate);

// The Positions and Staff rota settings pages, and the rota tab of the user editor.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class PositionTools(
    IStaffPositionService positions, IStaffBulkUpdateService bulk, IYoungWorkerService youngWorkers, AgentCaller caller, TimeProvider timeProvider)
{
    [McpServerTool(Name = "lanyard_positions_list", Title = "Positions", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The company's positions, such as Marshal, and the training each needs before someone can pick up its shifts.")]
    public async Task<List<PositionInfo>> ListAsync(bool includeArchived = false)
    {
        int companyId = await caller.GetCompanyIdAsync();
        List<StaffPosition> found = AgentCaller.Unwrap(await positions.GetPositionsAsync(companyId, includeArchived));
        Dictionary<Guid, List<string>> training = AgentCaller.Unwrap(await positions.GetRequiredCourseNamesAsync(await caller.GetScopeAsync(), companyId));

        return [.. found.Select(x => Describe(x, training.GetValueOrDefault(x.Id) ?? []))];
    }

    [McpServerTool(Name = "lanyard_positions_add", Title = "Add a position", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a position that staff can hold and shifts can be for.")]
    public async Task<PositionInfo> AddAsync(
        string name,
        string? description = null,
        [Description("Number of a colour in the rota's palette, from 0. Leave out for the next one.")] int? colour = null)
    {
        int companyId = await caller.GetCompanyIdAsync();
        int count = AgentCaller.Unwrap(await positions.GetPositionsAsync(companyId)).Count;

        return Describe(AgentCaller.Unwrap(await positions.SavePositionAsync(await caller.GetScopeAsync(), new StaffPosition
        {
            CompanyId = companyId,
            Name = name,
            Description = ToolFormat.Text(description, null),
            ColorIndex = CheckColour(colour) ?? count % BrandConstants.ChartCategoricalLight.Length,
            SortOrder = count
        })), []);
    }

    [McpServerTool(Name = "lanyard_positions_update", Title = "Change a position", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a position. Only what you pass is changed.")]
    public async Task<PositionInfo> UpdateAsync(
        Guid positionId,
        string? name = null,
        [Description("An empty string removes it.")] string? description = null,
        [Description("Number of a colour in the rota's palette, from 0.")] int? colour = null)
    {
        int companyId = await caller.GetCompanyIdAsync();
        StaffPosition position = await FindAsync(positionId);
        position.Name = name ?? position.Name;
        position.Description = ToolFormat.Text(description, position.Description);
        position.ColorIndex = CheckColour(colour) ?? position.ColorIndex;

        StaffPosition saved = AgentCaller.Unwrap(await positions.SavePositionAsync(await caller.GetScopeAsync(), position));
        Dictionary<Guid, List<string>> training = AgentCaller.Unwrap(await positions.GetRequiredCourseNamesAsync(await caller.GetScopeAsync(), companyId));

        return Describe(saved, training.GetValueOrDefault(saved.Id) ?? []);
    }

    [McpServerTool(Name = "lanyard_positions_archive", Title = "Archive a position", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Archives a position, so it can't be given to anyone or used on new shifts. Adding one with the same name brings it back.")]
    public async Task<bool> ArchiveAsync(Guid positionId) =>
        AgentCaller.Unwrap(await positions.DeactivatePositionAsync(await caller.GetScopeAsync(), positionId));

    [McpServerTool(Name = "lanyard_positions_training_get", Title = "Training a position needs", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The courses a position needs, and how many of the people who hold it are up to date.")]
    [RequiresFeature(CompanyFeature.Training)]
    public async Task<PositionTraining> TrainingAsync(Guid positionId)
    {
        LocationScope scope = await caller.GetScopeAsync();
        List<StaffPositionRequiredCourse> courses = AgentCaller.Unwrap(await positions.GetRequiredCoursesAsync(scope, positionId));
        TrainingCoverage coverage = AgentCaller.Unwrap(await positions.GetTrainingCoverageAsync(scope, positionId, [.. courses.Select(x => x.CourseId)]));

        return new PositionTraining(positionId, [.. courses.Select(x => new RequiredCourse(x.CourseId, x.Course?.Name, x.Course?.IsActive == false))],
            coverage.Holders, coverage.UpToDate, coverage.LocationName);
    }

    [McpServerTool(Name = "lanyard_positions_training_set", Title = "Set the training a position needs", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets which courses a position needs, replacing the current ones. People who hold it and haven't done a newly needed course are assigned it and emailed.")]
    [RequiresFeature(CompanyFeature.Training)]
    public async Task<TrainingAssigned> SetTrainingAsync(Guid positionId, [Description("Every course it needs. Empty for none.")] Guid[] courseIds) =>
        Describe(AgentCaller.Unwrap(await positions.SetRequiredCoursesAsync(await caller.GetScopeAsync(), positionId, [.. courseIds.Distinct()], await caller.GetUserIdAsync())));

    [McpServerTool(Name = "lanyard_staff_positions_list", Title = "Staff and their positions", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Everyone at a location with the positions they hold, and whether they have their own contract or time off allowances.")]
    public async Task<StaffAtLocation> StaffAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        int companyId = await caller.GetCompanyIdAsync();
        LocationScope scope = await caller.GetScopeAsync();
        List<StaffRotaSummary> staff = AgentCaller.Unwrap(await bulk.GetStaffAsync(scope, companyId, location));
        Dictionary<string, YoungWorkerStatus> young = AgentCaller.Unwrap(await youngWorkers.GetForCompanyAsync(scope, companyId, RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime)));

        return new StaffAtLocation(location, [.. staff.Select(x => new StaffPositionSummary(
            x.UserId, x.Name, [.. x.Positions.Select(p => new HeldPosition(p.PositionId, p.Name, p.IsPrimary))], x.HasContractOverride, x.AllowanceOverrideCount, young.ContainsKey(x.UserId)))]);
    }

    [McpServerTool(Name = "lanyard_staff_positions_get", Title = "Someone's positions", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The positions someone holds, and which is their main one.")]
    public async Task<List<HeldPosition>> GetForUserAsync([Description("From lanyard_people_list.")] string userId)
    {
        await caller.RequirePersonAsync(userId);

        return [.. AgentCaller.Unwrap(await positions.GetUserPositionsAsync(userId)).Select(Describe)];
    }

    [McpServerTool(Name = "lanyard_staff_positions_set", Title = "Set someone's positions", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Replaces the positions someone holds. Training a new position needs is assigned to them by email.")]
    public async Task<StaffPositionsSaved> SetForUserAsync(
        [Description("From lanyard_people_list.")] string userId,
        [Description("Every position they should hold. Empty for none.")] Guid[] positionIds,
        [Description("Their main position, which decides their contract and allowances. Leave out for the first one.")] Guid? primaryPositionId = null)
    {
        await caller.RequirePersonAsync(userId);
        await RequirePositionsAsync(positionIds);

        UserPositionsSaved saved = AgentCaller.Unwrap(await positions.SetUserPositionsAsync(
            await caller.GetScopeAsync(), userId, [.. positionIds.Distinct()], primaryPositionId, await caller.GetUserIdAsync()));

        // Read again: the saved rows don't carry the positions' names.
        return new StaffPositionsSaved([.. AgentCaller.Unwrap(await positions.GetUserPositionsAsync(userId)).Select(Describe)], Describe(saved.Training));
    }

    [McpServerTool(Name = "lanyard_staff_positions_set_many", Title = "Change positions for several people", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds, removes or replaces positions for several people at one location.")]
    public async Task<BulkPositionsResult> SetForManyAsync(
        string[] userIds,
        [Description("Add, Remove or Replace")] string mode,
        Guid[] positionIds,
        [Description("One of positionIds, to make it everyone's main position.")] Guid? primaryPositionId = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        await RequirePositionsAsync(positionIds);

        BulkPositionsApplied applied = AgentCaller.Unwrap(await bulk.ApplyPositionsAsync(
            await caller.GetScopeAsync(), await caller.GetCompanyIdAsync(), await caller.ResolveLocationAsync(locationId), [.. userIds.Distinct()],
            new BulkPositionChange(AgentCaller.ParseEnum<BulkPositionMode>(mode, nameof(mode)), [.. positionIds.Distinct()], primaryPositionId), await caller.GetUserIdAsync()));

        return new BulkPositionsResult(applied.Changed, Describe(applied.Training));
    }

    [McpServerTool(Name = "lanyard_staff_under_18_get", Title = "Someone's under-18 record", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The date of birth held for someone under 18, so the rota can apply the young worker limits. Empty when none is held.")]
    public async Task<UnderEighteenRecord> GetUnderEighteenAsync([Description("From lanyard_people_list.")] string userId)
    {
        await caller.RequirePersonAsync(userId);

        return Describe(userId, (await youngWorkers.GetAsync(await caller.GetScopeAsync(), userId, await caller.GetUserIdAsync())) is { IsSuccess: true } found
            ? found.Data
            : throw new McpException("You can't see that person's date of birth."));
    }

    [McpServerTool(Name = "lanyard_staff_under_18_set", Title = "Set someone's under-18 record", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Records the date of birth of someone under 18, or removes it. Never your own.")]
    public async Task<UnderEighteenRecord> SetUnderEighteenAsync(
        [Description("From lanyard_people_list.")] string userId,
        [Description("yyyy-MM-dd. An empty string removes it.")] string dateOfBirth)
    {
        await caller.RequirePersonAsync(userId);
        Result<YoungWorkerStatusView?> saved = await youngWorkers.SaveAsync(
            await caller.GetScopeAsync(), userId, ToolFormat.OptionalDay(dateOfBirth, null, nameof(dateOfBirth)), await caller.GetUserIdAsync());

        return Describe(userId, AgentCaller.Unwrap(saved));
    }

    private static UnderEighteenRecord Describe(string userId, YoungWorkerStatusView? x) =>
        new(userId, ToolFormat.OptionalDate(x?.DateOfBirth), ToolFormat.OptionalDate(x?.EighteenthBirthday), ToolFormat.OptionalDate(x?.SchoolLeavingDate));

    private static PositionInfo Describe(StaffPosition x, List<string> training) => new(x.Id, x.Name, x.Description, x.ColorIndex, !x.IsActive, training);

    private static HeldPosition Describe(UserPosition x) => new(x.StaffPositionId, x.StaffPosition?.Name, x.IsPrimary);

    private static TrainingAssigned Describe(RequiredTrainingAssignResult x) => new([.. x.Courses.Select(c => c.Name)], x.AlreadyOnIt, x.CouldNotAssign);

    private static int? CheckColour(int? colour) => colour is null || (colour >= 0 && colour < BrandConstants.ChartCategoricalLight.Length)
        ? colour
        : throw new McpException($"colour must be between 0 and {BrandConstants.ChartCategoricalLight.Length - 1}.");

    private async Task<StaffPosition> FindAsync(Guid positionId) =>
        AgentCaller.Unwrap(await positions.GetPositionsAsync(await caller.GetCompanyIdAsync())).FirstOrDefault(x => x.Id == positionId)
            ?? throw new McpException("There is no such position. Call lanyard_positions_list.");

    // The pages only offer positions in use, so an archived or unknown id is refused, not dropped.
    private async Task RequirePositionsAsync(Guid[] positionIds)
    {
        HashSet<Guid> known = [.. AgentCaller.Unwrap(await positions.GetPositionsAsync(await caller.GetCompanyIdAsync())).Select(x => x.Id)];

        if (positionIds.Any(x => !known.Contains(x)))
        {
            throw new McpException("There is no such position. Call lanyard_positions_list.");
        }
    }
}
