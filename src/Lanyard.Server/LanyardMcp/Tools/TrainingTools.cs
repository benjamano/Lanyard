using System.ComponentModel;
using Lanyard.Application.Services.Compliance;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Training;
using Lanyard.Infrastructure.DTO.Compliance;
using Lanyard.Infrastructure.DTO.Training;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record MyCourseInfo(Guid AssignmentId, string Course, string Status, string? Due, string Assigned, string? Completed, int? LatestScorePercent, int Attempts);

public record MyCourseList(List<MyCourseInfo> Courses);

public record CourseSectionInfo(Guid SectionId, string Title, string BodyHtml);

public record MyCourseContent(Guid AssignmentId, string Course, string? Description, string Status, string? Due, int PassMarkPercent, int QuizQuestions, List<CourseSectionInfo> Sections);

public record CourseSummaryInfo(Guid Id, string Name, string? Description, int? LocationId, string? Location, bool SharedWithOtherLocations, int PassMarkPercent, int? RepeatsEveryMonths, bool AutoAssignNewStaff, bool CanChange);

public record CourseList(List<CourseSummaryInfo> Courses);

public record CourseOptionInfo(string Text, bool Correct);

public record CourseQuestionInfo(Guid QuestionId, string Question, List<CourseOptionInfo> Options);

public record CourseInfo(CourseSummaryInfo Course, List<CourseSectionInfo> Sections, List<CourseQuestionInfo> Questions);

public record CourseQuestionOptionInput([property: Description("The answer as shown.")] string Text, [property: Description("Exactly one option must be correct.")] bool Correct);

public record AssignmentInfo(Guid AssignmentId, Guid CourseId, string? Course, string UserId, string Name, string Status, string Assigned, string? Due, string? Started, string? Completed, int? LatestScorePercent, int Attempts);

public record AssignmentList(List<AssignmentInfo> Assignments);

public record AssignmentTimingInfo(string Section, string Opened, string? Left, double? Minutes);

public record AssignmentTimings(Guid AssignmentId, List<AssignmentTimingInfo> Sections);

public record TrainingAssigned(int Assigned, int AlreadyHadIt, int NotAtYourLocation);

public record TrainingDone(string Message);

public record TraineeScore(string UserId, string Name, int ScorePercent, int Attempt, string Submitted);

public record TraineeTime(string UserId, string Name, double Minutes, string Completed);

public record CourseSectionTime(string Section, double AverageMinutes, int People);

public record CourseReport(
    Guid CourseId, int Assigned, int NotStarted, int InProgress, int Overdue, int Completed, int Attempted, int PassedLatestAttempt, int FailedLatestAttempt, int PassMarkPercent,
    double? AverageMinutes, List<CourseSectionTime> Sections, List<TraineeScore> TopScores, List<TraineeTime> FastestFromStartToFinish);

public record ComplianceItemInfo(string UserId, string Name, string Detail, string Date);

public record ComplianceSectionInfo(string Section, int People, int Items, List<ComplianceItemInfo> Rows);

public record ComplianceInfo(string Location, int ExpiryWindowDays, List<ComplianceSectionInfo> Sections);

// The My training page. Doing a course, and the quiz above all, has no tool: a completed course is
// evidence that this person did it themselves.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.Training)]
public class MyTrainingTools(ICourseAssignmentService assignments, ICertificateService certificates, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_training_mine", Title = "My training", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Your own courses: what's still to do and what you've finished. You have to take a course yourself, in Lanyard.")]
    public async Task<MyCourseList> MineAsync()
    {
        List<CourseAssignment> mine = AgentCaller.Unwrap(await assignments.GetAssignmentsForUserAsync(await caller.GetUserIdAsync()));

        return new MyCourseList([.. mine.OrderBy(x => x.CompletedDate is not null).ThenBy(x => x.DueDate ?? DateTime.MaxValue).Select(x => new MyCourseInfo(
            x.Id, x.Course?.Name ?? "Unknown course", x.GetStatus().ToString(), TrainingText.DueDay(x.DueDate), AgentText.Date(x.AssignedDate), AgentText.Date(x.CompletedDate),
            TrainingText.LatestScore(x), x.Attempts.Count))]);
    }

    [McpServerTool(Name = "lanyard_training_read_my_course", Title = "Read one of my courses", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The text of a course assigned to you. The quiz isn't included, and reading it here doesn't count towards finishing the course.")]
    public async Task<MyCourseContent> ReadMineAsync(Guid assignmentId)
    {
        CourseAssignment assignment = AgentCaller.Unwrap(await assignments.GetAssignmentAsync(assignmentId, await caller.GetUserIdAsync()));
        Course course = assignment.Course!;

        return new MyCourseContent(assignment.Id, course.Name, course.Description, assignment.GetStatus().ToString(), TrainingText.DueDay(assignment.DueDate),
            course.PassMarkPercent, course.Questions.Count, [.. course.Sections.Select(x => new CourseSectionInfo(x.Id, x.Title, x.BodyHtml))]);
    }

    [McpServerTool(Name = "lanyard_training_my_certificate", Title = "My training certificate", ReadOnly = true, OpenWorld = false)]
    [Description("The certificate, as a PDF, for a course you have finished.")]
    public async Task<List<ContentBlock>> CertificateAsync(Guid assignmentId, CancellationToken cancellationToken) =>
        AgentFile.From("Training Certificate.pdf", "application/pdf",
            AgentCaller.Unwrap(await certificates.GenerateCertificatePdfAsync(assignmentId, await caller.GetUserIdAsync(), cancellationToken)));
}

// The Courses pages. The service lets a Manager change their own location's courses only.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Training)]
public class CourseTools(ICourseService courses, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_courses_list", Title = "List courses", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Training courses at your location, and ones other locations share with it.")]
    public async Task<CourseList> ListAsync([Description("Admins only: every location's courses.")] bool allLocations = false)
    {
        LocationScope scope = await caller.GetScopeAsync();

        return new CourseList([.. AgentCaller.Unwrap(await courses.GetCoursesAsync(scope, allLocations)).Select(x => Summarise(x, scope))]);
    }

    [McpServerTool(Name = "lanyard_courses_get", Title = "Get a course", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A course with its sections and quiz, answers included. Don't pass the answers on to people taking it.")]
    public async Task<CourseInfo> GetAsync(Guid courseId) => Describe(await LoadAsync(courseId), await caller.GetScopeAsync());

    [McpServerTool(Name = "lanyard_courses_add", Title = "Add a course", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes an empty course. Add sections and quiz questions with their own tools; nobody can finish a course that has no questions.")]
    public async Task<CourseInfo> AddAsync(
        string name,
        string? description = null,
        int passMarkPercent = 80,
        [Description("Everyone who finishes it has to do it again after this many months.")] int? repeatsEveryMonths = null,
        [Description("Assign it to every new member of staff.")] bool autoAssignNewStaff = false,
        [Description("Let the company's other locations use it.")] bool sharedWithOtherLocations = false,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        Course saved = AgentCaller.Unwrap(await courses.SaveCourseAsync(new Course
        {
            Name = name,
            Description = description,
            PassMarkPercent = passMarkPercent,
            RecurrenceMonths = repeatsEveryMonths,
            AutoAssignOnUserCreation = autoAssignNewStaff,
            IsShared = sharedWithOtherLocations,
            LocationId = await caller.ResolveLocationAsync(locationId)
        }, await caller.GetScopeAsync()));

        return await GetAsync(saved.Id);
    }

    [McpServerTool(Name = "lanyard_courses_update", Title = "Change a course", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a course's details. Only what you pass is changed; an empty string clears the description.")]
    public async Task<CourseInfo> UpdateAsync(
        Guid courseId,
        string? name = null,
        string? description = null,
        int? passMarkPercent = null,
        [Description("0 to stop it repeating.")] int? repeatsEveryMonths = null,
        bool? autoAssignNewStaff = null,
        bool? sharedWithOtherLocations = null,
        [Description("Admins only: move the course to another location.")] int? locationId = null)
    {
        Course course = await LoadAsync(courseId);
        LocationScope scope = await caller.GetScopeAsync();

        if (locationId is not null && !scope.IsAdmin)
        {
            throw new McpException("Only an Admin can move a course to another location.");
        }

        course.Name = name ?? course.Name;
        course.Description = AgentText.Change(description, course.Description);
        course.PassMarkPercent = passMarkPercent ?? course.PassMarkPercent;
        course.RecurrenceMonths = repeatsEveryMonths switch { null => course.RecurrenceMonths, 0 => null, int months => months };
        course.AutoAssignOnUserCreation = autoAssignNewStaff ?? course.AutoAssignOnUserCreation;
        course.IsShared = sharedWithOtherLocations ?? course.IsShared;
        course.LocationId = locationId is null ? course.LocationId : await caller.ResolveLocationAsync(locationId);
        AgentCaller.Unwrap(await courses.SaveCourseAsync(course, scope));

        return await GetAsync(courseId);
    }

    [McpServerTool(Name = "lanyard_courses_delete", Title = "Delete a course", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a course. People who haven't finished it lose it from their training. It can't be brought back in Lanyard.")]
    public async Task<TrainingDone> DeleteAsync(Guid courseId)
    {
        Course course = await LoadAsync(courseId);
        AgentCaller.Unwrap(await courses.DeleteCourseAsync(courseId, await caller.GetScopeAsync()));

        return new TrainingDone($"Deleted {course.Name}.");
    }

    [McpServerTool(Name = "lanyard_courses_save_section", Title = "Add or change a course section", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a section to the end of a course, or changes one if you pass its id. People see changes straight away.")]
    public async Task<CourseInfo> SaveSectionAsync(
        Guid courseId,
        [Description("Leave out to add a new section.")] Guid? sectionId = null,
        [Description("Needed for a new section.")] string? title = null,
        [Description("Simple HTML: paragraphs, headings, lists, links and images. Replaces the whole section.")] string? bodyHtml = null)
    {
        Course course = await LoadAsync(courseId);

        // The service finds a section by id alone, so it has to be shown to be this course's.
        CourseSection? existing = sectionId is null ? null
            : course.Sections.FirstOrDefault(x => x.Id == sectionId) ?? throw new McpException("That section isn't in this course.");

        AgentCaller.Unwrap(await courses.SaveSectionAsync(new CourseSection
        {
            Id = existing?.Id ?? Guid.Empty,
            CourseId = courseId,
            Title = title ?? existing?.Title ?? string.Empty,
            BodyHtml = bodyHtml ?? existing?.BodyHtml ?? string.Empty
        }, await caller.GetScopeAsync()));

        return await GetAsync(courseId);
    }

    [McpServerTool(Name = "lanyard_courses_save_question", Title = "Add or change a quiz question", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a question to the end of a course's quiz, or changes one if you pass its id. Options replace the old ones: at least two, one of them correct.")]
    public async Task<CourseInfo> SaveQuestionAsync(
        Guid courseId,
        [Description("Leave out to add a new question.")] Guid? questionId = null,
        [Description("Needed for a new question.")] string? question = null,
        [Description("In the order to show them. Needed for a new question.")] CourseQuestionOptionInput[]? options = null)
    {
        Course course = await LoadAsync(courseId);
        CourseQuestion? existing = questionId is null ? null
            : course.Questions.FirstOrDefault(x => x.Id == questionId) ?? throw new McpException("That question isn't in this course.");
        Guid id = existing?.Id ?? Guid.Empty;

        // An option that reads the same keeps its id, so past answers still point at it.
        List<CourseQuestionOption> kept = [.. existing?.Options ?? []];
        List<CourseQuestionOption> wanted = options is null
            ? [.. kept.Select(x => new CourseQuestionOption { Id = x.Id, QuestionId = id, OptionText = x.OptionText, IsCorrect = x.IsCorrect, SortOrder = x.SortOrder })]
            : [.. options.Select((option, i) =>
            {
                CourseQuestionOption? same = kept.FirstOrDefault(x => x.OptionText == option.Text.Trim());
                kept.Remove(same!);

                return new CourseQuestionOption { Id = same?.Id ?? Guid.Empty, QuestionId = id, OptionText = option.Text, IsCorrect = option.Correct, SortOrder = i };
            })];

        AgentCaller.Unwrap(await courses.SaveQuestionAsync(
            new CourseQuestion { Id = id, CourseId = courseId, QuestionText = question ?? existing?.QuestionText ?? string.Empty, Options = wanted }, await caller.GetScopeAsync()));

        return await GetAsync(courseId);
    }

    [McpServerTool(Name = "lanyard_courses_remove_part", Title = "Remove a section or question", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes a section or a quiz question from a course, by its id. It can't be brought back in Lanyard.")]
    public async Task<CourseInfo> RemovePartAsync(Guid courseId, [Description("A sectionId or questionId from the course.")] Guid partId)
    {
        Course course = await LoadAsync(courseId);

        if (course.Sections.Any(x => x.Id == partId))
        {
            AgentCaller.Unwrap(await courses.DeleteSectionAsync(partId, await caller.GetScopeAsync()));
        }
        else if (course.Questions.Any(x => x.Id == partId))
        {
            AgentCaller.Unwrap(await courses.DeleteQuestionAsync(partId, await caller.GetScopeAsync()));
        }
        else
        {
            throw new McpException("That section or question isn't in this course.");
        }

        return await GetAsync(courseId);
    }

    [McpServerTool(Name = "lanyard_courses_reorder", Title = "Reorder a course", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Puts a course's sections, its questions, or both in a new order. Pass every id, in the order you want.")]
    public async Task<CourseInfo> ReorderAsync(Guid courseId, Guid[]? sectionIds = null, Guid[]? questionIds = null)
    {
        Course course = await LoadAsync(courseId);

        if (sectionIds is not null)
        {
            RequireAll(sectionIds, course.Sections.Select(x => x.Id), nameof(sectionIds));
            AgentCaller.Unwrap(await courses.ReorderSectionsAsync(courseId, [.. sectionIds], await caller.GetScopeAsync()));
        }

        if (questionIds is not null)
        {
            RequireAll(questionIds, course.Questions.Select(x => x.Id), nameof(questionIds));
            AgentCaller.Unwrap(await courses.ReorderQuestionsAsync(courseId, [.. questionIds], await caller.GetScopeAsync()));
        }

        return await GetAsync(courseId);
    }

    private static void RequireAll(Guid[] passed, IEnumerable<Guid> actual, string name)
    {
        if (!passed.Order().SequenceEqual(actual.Order()))
        {
            throw new McpException($"{name} must have each of the course's ids exactly once.");
        }
    }

    private async Task<Course> LoadAsync(Guid courseId) => AgentCaller.Unwrap(await courses.GetCourseAsync(courseId, await caller.GetScopeAsync()));

    private static CourseSummaryInfo Summarise(Course x, LocationScope scope) => new(
        x.Id, x.Name, x.Description, x.LocationId, x.Location?.GetDisplayName(), x.IsShared, x.PassMarkPercent, x.RecurrenceMonths, x.AutoAssignOnUserCreation,
        scope.IsAdmin || x.LocationId == scope.LocationId);

    private static CourseInfo Describe(Course x, LocationScope scope) => new(
        Summarise(x, scope),
        [.. x.Sections.Select(s => new CourseSectionInfo(s.Id, s.Title, s.BodyHtml))],
        [.. x.Questions.Select(q => new CourseQuestionInfo(q.Id, q.QuestionText, [.. q.Options.Select(o => new CourseOptionInfo(o.OptionText, o.IsCorrect))]))]);
}

// The Training page: who has which course, and how they're doing. Assignment ids are always checked
// against the course's list first, because the service changes any assignment it's given.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Training)]
public class TrainingManagerTools(ICourseAssignmentService assignments, ICourseService courses, ITrainingAnalyticsService analytics, AgentCaller caller, AgentLookups lookups)
{
    [McpServerTool(Name = "lanyard_training_assignments", Title = "Training assignments", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Who has a course and how they're doing, or what one person has been assigned. Pass a course or a person.")]
    public async Task<AssignmentList> AssignmentsAsync(Guid? courseId = null, string? userId = null)
    {
        Dictionary<string, string> names = await lookups.GetNamesAsync();
        List<CourseAssignment> found;

        if (courseId is Guid course)
        {
            Course loaded = await RequireCourseAsync(course);
            found = [.. AgentCaller.Unwrap(await assignments.GetAssignmentsForCourseAsync(course, await caller.GetScopeAsync())).Where(x => userId is null || x.UserId == userId)];
            found.ForEach(x => x.Course = loaded);
        }
        else if (userId is not null)
        {
            await RequirePeopleHereAsync([userId]);
            found = AgentCaller.Unwrap(await assignments.GetAssignmentsForUserAsync(userId, await caller.GetScopeAsync()));
        }
        else
        {
            throw new McpException("Pass a courseId or a userId.");
        }

        return new AssignmentList([.. found.Select(x => Describe(x, names))]);
    }

    [McpServerTool(Name = "lanyard_training_assign", Title = "Assign a course", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Assigns a course to people at your location and emails each of them. Anyone who already has it open is skipped.")]
    public async Task<TrainingAssigned> AssignAsync(Guid courseId, string[] userIds, [Description("Finish by this day, yyyy-MM-dd.")] string? dueDate = null)
    {
        await RequireCourseAsync(courseId);
        await RequirePeopleHereAsync(userIds);
        BulkAssignResult result = AgentCaller.Unwrap(await assignments.AssignCourseToUsersAsync(
            courseId, [.. userIds], await caller.GetUserIdAsync(), ParseDue(dueDate, nameof(dueDate)), await caller.GetScopeAsync()));

        return new TrainingAssigned(result.AssignedCount, result.SkippedDuplicateCount, result.SkippedOutsideLocationCount);
    }

    [McpServerTool(Name = "lanyard_training_set_due_date", Title = "Change a training due date", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes when someone has to finish a course by. They get another reminder email before the new date.")]
    public async Task<AssignmentInfo> SetDueDateAsync(Guid courseId, Guid assignmentId, [Description("yyyy-MM-dd, or an empty string for no due date.")] string dueDate)
    {
        await RequireAssignmentAsync(courseId, assignmentId);
        AgentCaller.Unwrap(await assignments.UpdateAssignmentDueDateAsync(assignmentId, ParseDue(dueDate, nameof(dueDate))));

        return Describe(await RequireAssignmentAsync(courseId, assignmentId), await lookups.GetNamesAsync());
    }

    [McpServerTool(Name = "lanyard_training_unassign", Title = "Unassign a course", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes a course off someone, with their progress and any certificate for it. They lose access until it's assigned again.")]
    public async Task<TrainingDone> UnassignAsync(Guid courseId, Guid assignmentId)
    {
        await RequireAssignmentAsync(courseId, assignmentId);
        AgentCaller.Unwrap(await assignments.UnassignAsync(assignmentId));

        return new TrainingDone("Unassigned.");
    }

    [McpServerTool(Name = "lanyard_training_timings", Title = "Time spent on a course", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How long one person spent in each section of a course.")]
    public async Task<AssignmentTimings> TimingsAsync(Guid courseId, Guid assignmentId)
    {
        await RequireAssignmentAsync(courseId, assignmentId);

        return new AssignmentTimings(assignmentId, [.. AgentCaller.Unwrap(await assignments.GetSectionTimingsForAssignmentAsync(assignmentId))
            .Select(x => new AssignmentTimingInfo(x.SectionTitle, AgentText.DateAndTime(x.EnteredDate), AgentText.DateAndTime(x.LeftDate), Round(x.DurationMinutes)))]);
    }

    [McpServerTool(Name = "lanyard_training_report", Title = "Course report", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How a course is going: completion, pass rates, average time per section, top scores and quickest finishers.")]
    public async Task<CourseReport> ReportAsync(Guid courseId)
    {
        await RequireCourseAsync(courseId);
        LocationScope scope = await caller.GetScopeAsync();
        Dictionary<string, string> names = await lookups.GetNamesAsync();
        CourseCompletionSummary summary = AgentCaller.Unwrap(await analytics.GetCourseCompletionSummaryAsync(courseId, scope));
        CourseTimingSummary timing = AgentCaller.Unwrap(await assignments.GetCourseTimingSummaryAsync(courseId, scope));
        List<TraineeScoreRankingRow> scores = AgentCaller.Unwrap(await analytics.GetTopScoringTraineesAsync(courseId, scope));
        List<TraineeTimingRankingRow> fastest = AgentCaller.Unwrap(await analytics.GetFastestCompletionsAsync(courseId, scope));

        return new CourseReport(courseId, summary.TotalAssignments, summary.NotStartedCount, summary.InProgressCount, summary.OverdueCount, summary.CompletedCount,
            summary.AttemptedCount, summary.LatestAttemptPassedCount, summary.LatestAttemptFailedCount, summary.PassMarkPercent, Round(timing.AverageTotalMinutes),
            [.. timing.Sections.Select(x => new CourseSectionTime(x.SectionTitle, Math.Round(x.AverageMinutes, 1), x.SampleCount))],
            [.. scores.Select(x => new TraineeScore(x.UserId, Name(names, x.UserId), x.ScorePercent, x.AttemptNumber, AgentText.DateAndTime(x.SubmittedDate)))],
            [.. fastest.Select(x => new TraineeTime(x.UserId, Name(names, x.UserId), Math.Round(x.DurationMinutes, 1), AgentText.DateAndTime(x.CompletedDate)))]);
    }

    private async Task<Course> RequireCourseAsync(Guid courseId) => AgentCaller.Unwrap(await courses.GetCourseAsync(courseId, await caller.GetScopeAsync()));

    private async Task<CourseAssignment> RequireAssignmentAsync(Guid courseId, Guid assignmentId)
    {
        await RequireCourseAsync(courseId);

        return AgentCaller.Unwrap(await assignments.GetAssignmentsForCourseAsync(courseId, await caller.GetScopeAsync())).FirstOrDefault(x => x.Id == assignmentId)
            ?? throw new McpException("That assignment isn't on this course.");
    }

    // The page's people picker. The service checks a Manager's choices but takes any user id from an Admin.
    private async Task RequirePeopleHereAsync(string[] userIds)
    {
        HashSet<string> here = [.. (await lookups.GetPeopleHereAsync()).Select(x => x.Id)];

        if (userIds.Length == 0 || userIds.Any(x => !here.Contains(x)))
        {
            throw new McpException("Choose people who work at your current location.");
        }
    }

    private static DateTime? ParseDue(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? null : AgentCaller.ParseDate(value, name).ToDateTime(TimeOnly.MinValue);

    private static double? Round(double? minutes) => minutes is double value ? Math.Round(value, 1) : null;

    private static string Name(Dictionary<string, string> names, string userId) => names.GetValueOrDefault(userId, "Someone who has left");

    private static AssignmentInfo Describe(CourseAssignment x, Dictionary<string, string> names) => new(
        x.Id, x.CourseId, x.Course?.Name, x.UserId, Name(names, x.UserId), x.GetStatus().ToString(), AgentText.Date(x.AssignedDate), TrainingText.DueDay(x.DueDate),
        AgentText.DateAndTime(x.StartedDate), AgentText.DateAndTime(x.CompletedDate), TrainingText.LatestScore(x), x.Attempts.Count);
}

// The Compliance page.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class ComplianceTools(IComplianceService compliance, AgentCaller caller, AgentLookups lookups)
{
    [McpServerTool(Name = "lanyard_compliance_summary", Title = "Compliance", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Who has overdue training, and whose documents have expired or are about to.")]
    public async Task<ComplianceInfo> SummaryAsync(
        [Description("Count documents expiring within this many days, 1 to 365.")] int expiryWindowDays = ComplianceQuery.DefaultExpiryWindowDays,
        [Description("Admins can leave this out for every location. Managers always get their own.")] int? locationId = null,
        CancellationToken cancellationToken = default)
    {
        int? location = locationId is null ? null : await caller.ResolveLocationAsync(locationId);
        int days = Math.Clamp(expiryWindowDays, ComplianceQuery.MinExpiryWindowDays, ComplianceQuery.MaxExpiryWindowDays);
        ComplianceSummary summary = AgentCaller.Unwrap(await compliance.GetSummaryAsync(await caller.GetScopeAsync(), new ComplianceQuery(location, days), cancellationToken));

        // The page leaves out the sections of a feature that's switched off.
        bool training = await lookups.IsFeatureOnAsync(CompanyFeature.Training);
        bool documents = await lookups.IsFeatureOnAsync(CompanyFeature.Onboarding);

        return new ComplianceInfo(summary.LocationName, summary.ExpiryWindowDays,
            [.. summary.Sections.Where(x => x.Kind == ComplianceSectionKind.OverdueTraining ? training : documents)
                .Select(x => new ComplianceSectionInfo(x.Kind.ToString(), x.PeopleCount, x.ItemCount,
                    [.. x.Rows.Select(row => new ComplianceItemInfo(row.UserId, row.DisplayName, row.Detail, AgentText.Date(DateOnly.FromDateTime(row.Date))))]))]);
    }
}

internal static class TrainingText
{
    // Due dates are stored as the end of the day in UTC, so converting to venue time would move
    // them to the next day in summer.
    public static string? DueDay(DateTime? due) => due is DateTime value ? AgentText.Date(DateOnly.FromDateTime(value)) : null;

    public static int? LatestScore(CourseAssignment assignment) => assignment.Attempts.OrderByDescending(x => x.AttemptNumber).FirstOrDefault()?.ScorePercent;
}
