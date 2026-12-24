using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.Branding;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Training;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services.Training;

public class CourseAssignmentService(
    IDbContextFactory<ApplicationDbContext> factory,
    IEmailService emailService,
    IOptions<EmailOptions> emailOptions,
    ITrainingBrandingResolver brandingResolver,
    ICertificateService certificateService,
    ILogger<CourseAssignmentService> logger) : ICourseAssignmentService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly IEmailService _emailService = emailService;
    private readonly IOptions<EmailOptions> _emailOptions = emailOptions;
    private readonly ITrainingBrandingResolver _brandingResolver = brandingResolver;
    private readonly ICertificateService _certificateService = certificateService;
    private readonly ILogger<CourseAssignmentService> _logger = logger;

    public async Task<Result<CourseAssignment>> AssignCourseAsync(Guid courseId, string userId, string assignedByUserId, DateTime? dueDate, LocationScope scope, bool sendAssignedEmail = true)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Course? course = await ctx.Courses
                .AsNoTracking()
                .TagWith("Active course with its location, to check the assigner can use it")
                .TagWithCallSite()
                .Include(x => x.Location)
                .FirstOrDefaultAsync(x => x.Id == courseId && x.IsActive);

            if (course is null)
            {
                return Result<CourseAssignment>.Fail("Course not found.");
            }

            if (!IsCourseInScope(course, scope))
            {
                return Result<CourseAssignment>.Fail("You do not have access to this course.");
            }

            bool userExists = await ctx.Users.TagWith("Whether the user exists, before assigning a course").TagWithCallSite().AnyAsync(x => x.Id == userId);

            if (!userExists)
            {
                return Result<CourseAssignment>.Fail("User not found.");
            }

            bool alreadyAssigned = await ctx.CourseAssignments.TagWith("Whether the user already has this course assigned and not yet completed").TagWithCallSite().AnyAsync(x =>
                x.CourseId == courseId && x.UserId == userId && x.IsActive && x.CompletedDate == null);

            if (alreadyAssigned)
            {
                return Result<CourseAssignment>.Fail("This course is already assigned to that user.");
            }

            int? assignmentLocationId;

            if (scope.IsAdmin)
            {
                assignmentLocationId = course.LocationId;
            }
            else
            {
                bool userInScope = await ctx.UserLocationMemberships.TagWith("Whether the user works at the assigning manager's location").TagWithCallSite().AnyAsync(x => x.UserId == userId && x.LocationId == scope.LocationId);

                if (!userInScope)
                {
                    return Result<CourseAssignment>.Fail("This user is not a member of your location.");
                }

                assignmentLocationId = scope.LocationId;
            }

            DateTime? normalizedDueDate = NormalizeDueDate(dueDate);

            CourseAssignment assignment = new()
            {
                Id = Guid.NewGuid(),
                CourseId = courseId,
                UserId = userId,
                AssignedByUserId = assignedByUserId,
                AssignedDate = DateTime.UtcNow,
                DueDate = normalizedDueDate,
                IsActive = true,
                LocationId = assignmentLocationId
            };

            ctx.CourseAssignments.Add(assignment);
            await ctx.SaveChangesAsync();

            if (sendAssignedEmail)
            {
                await SendAssignedEmailSafeAsync(ctx, assignment, course.Name);
            }

            return Result<CourseAssignment>.Ok(assignment);
        }
        catch (Exception ex)
        {
            return Result<CourseAssignment>.Fail($"Failed to assign course: {ex.Message}");
        }
    }

    public async Task<Result<List<CourseAssignment>>> GetAssignmentsForUserAsync(string userId, LocationScope? scope = null)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // A null scope means "this user looking at their own training", where assignments from
            // every location they belong to should show. A non-null scope means a manager is
            // viewing someone else's record, and must not reach outside their own location.
            // Hoisted into locals because LocationScope is a record - EF cannot translate its
            // compiler-generated == operator inside an expression tree.
            bool unrestricted = scope is null || scope.IsAdmin;
            int? scopeLocationId = scope?.LocationId;

            List<CourseAssignment> assignments = await ctx.CourseAssignments
                .AsNoTracking()
                .TagWith("The user's active course assignments with courses and attempts, for their training list")
                .TagWithCallSite()
                .Where(x => x.UserId == userId && x.IsActive && (x.Course!.IsActive || x.CompletedDate != null)
                    && (unrestricted || x.LocationId == scopeLocationId))
                .Include(x => x.Course)
                .Include(x => x.Attempts)
                .OrderBy(x => x.AssignedDate)
                .ToListAsync();

            return Result<List<CourseAssignment>>.Ok(assignments);
        }
        catch (Exception ex)
        {
            return Result<List<CourseAssignment>>.Fail($"Failed to retrieve assignments: {ex.Message}");
        }
    }

    public async Task<Result<CourseAssignment>> GetAssignmentAsync(Guid assignmentId, string requestingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? assignment = await ctx.CourseAssignments
                .AsNoTracking()
                .TagWith("One assignment with course sections, questions and attempts, for the training page")
                .TagWithCallSite()
                .Include(x => x.Course!).ThenInclude(c => c.Sections.Where(s => s.IsActive))
                .Include(x => x.Course!).ThenInclude(c => c.Questions.Where(q => q.IsActive)).ThenInclude(q => q.Options.Where(o => o.IsActive))
                .Include(x => x.Attempts).ThenInclude(a => a.Answers)
                .FirstOrDefaultAsync(x => x.Id == assignmentId && x.IsActive && (x.Course!.IsActive || x.CompletedDate != null));

            if (assignment is null)
            {
                return Result<CourseAssignment>.Fail("Assignment not found.");
            }

            if (assignment.UserId != requestingUserId)
            {
                return Result<CourseAssignment>.Fail("You do not have access to this assignment.");
            }

            assignment.Course!.Sections = [.. assignment.Course.Sections.OrderBy(x => x.SortOrder)];
            assignment.Course.Questions = [.. assignment.Course.Questions.OrderBy(x => x.SortOrder)];

            foreach (CourseQuestion question in assignment.Course.Questions)
            {
                question.Options = [.. question.Options.OrderBy(x => x.SortOrder)];
            }

            return Result<CourseAssignment>.Ok(assignment);
        }
        catch (Exception ex)
        {
            return Result<CourseAssignment>.Fail($"Failed to retrieve assignment: {ex.Message}");
        }
    }

    public async Task<Result<bool>> ShouldShowCourseWalkthroughAsync(string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            var user = await ctx.Users
                .AsNoTracking()
                .TagWith("When the user finished the course walkthrough, to decide whether to show it")
                .TagWithCallSite()
                .Where(x => x.Id == userId)
                .Select(x => new { x.CourseWalkthroughCompletedDate })
                .FirstOrDefaultAsync();

            if (user is null)
            {
                return Result<bool>.Fail("User not found.");
            }

            return Result<bool>.Ok(user.CourseWalkthroughCompletedDate is null);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to check the course walkthrough: {ex.Message}");
        }
    }

    public async Task<Result<bool>> MarkCourseWalkthroughCompletedAsync(string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            UserProfile? user = await ctx.Users.TagWith("The user, to record that they finished the course walkthrough").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == userId);

            if (user is null)
            {
                return Result<bool>.Fail("User not found.");
            }

            if (user.CourseWalkthroughCompletedDate is null)
            {
                user.CourseWalkthroughCompletedDate = DateTime.UtcNow;
                await ctx.SaveChangesAsync();
                _logger.LogInformation("User {UserId} finished the course walkthrough", userId);
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to save the course walkthrough: {ex.Message}");
        }
    }

    public async Task<Result<CourseAssignment>> StartAssignmentAsync(Guid assignmentId, string requestingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? assignment = await ctx.CourseAssignments.TagWith("The active assignment to start").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == assignmentId && x.IsActive);

            if (assignment is null)
            {
                return Result<CourseAssignment>.Fail("Assignment not found.");
            }

            if (assignment.UserId != requestingUserId)
            {
                return Result<CourseAssignment>.Fail("You do not have access to this assignment.");
            }

            if (assignment.StartedDate is null)
            {
                assignment.StartedDate = DateTime.UtcNow;
                await ctx.SaveChangesAsync();
            }

            return Result<CourseAssignment>.Ok(assignment);
        }
        catch (Exception ex)
        {
            return Result<CourseAssignment>.Fail($"Failed to start assignment: {ex.Message}");
        }
    }

    public async Task<Result<QuizGradeResult>> SubmitQuizAttemptAsync(Guid assignmentId, string requestingUserId, Dictionary<Guid, Guid> answers)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? assignment = await ctx.CourseAssignments
                .TagWith("The assignment with its course and attempts, to grade a quiz submission")
                .TagWithCallSite()
                .Include(x => x.Course)
                .Include(x => x.Attempts)
                .FirstOrDefaultAsync(x => x.Id == assignmentId && x.IsActive);

            if (assignment is null)
            {
                return Result<QuizGradeResult>.Fail("Assignment not found.");
            }

            if (assignment.UserId != requestingUserId)
            {
                return Result<QuizGradeResult>.Fail("You do not have access to this assignment.");
            }

            List<CourseQuestion> questions = await ctx.CourseQuestions
                .AsNoTracking()
                .TagWith("Active questions and options of the course, to grade the quiz")
                .TagWithCallSite()
                .Include(x => x.Options)
                .Where(x => x.CourseId == assignment.CourseId && x.IsActive)
                .ToListAsync();

            if (questions.Count == 0)
            {
                return Result<QuizGradeResult>.Fail("This course has no quiz questions.");
            }

            int attemptNumber = assignment.Attempts.Count + 1;

            CourseQuizAttempt attempt = new()
            {
                Id = Guid.NewGuid(),
                AssignmentId = assignment.Id,
                AttemptNumber = attemptNumber,
                SubmittedDate = DateTime.UtcNow
            };

            List<QuizQuestionResult> questionResults = [];
            int correctCount = 0;

            foreach (CourseQuestion question in questions)
            {
                bool wasCorrect = false;

                if (answers.TryGetValue(question.Id, out Guid selectedOptionId))
                {
                    CourseQuestionOption? selectedOption = question.Options.FirstOrDefault(x => x.Id == selectedOptionId && x.IsActive);
                    wasCorrect = selectedOption?.IsCorrect ?? false;

                    CourseQuizAttemptAnswer answerEntity = new()
                    {
                        Id = Guid.NewGuid(),
                        AttemptId = attempt.Id,
                        QuestionId = question.Id,
                        SelectedOptionId = selectedOptionId,
                        WasCorrect = wasCorrect
                    };

                    ctx.CourseQuizAttemptAnswers.Add(answerEntity);
                    attempt.Answers.Add(answerEntity);
                }

                questionResults.Add(new QuizQuestionResult(question.Id, wasCorrect));

                if (wasCorrect)
                {
                    correctCount++;
                }
            }

            int scorePercent = (int)Math.Round(correctCount * 100.0 / questions.Count);
            bool passed = scorePercent >= assignment.Course!.PassMarkPercent;

            attempt.ScorePercent = scorePercent;
            attempt.Passed = passed;

            ctx.CourseQuizAttempts.Add(attempt);

            // Captured before the save, because afterwards "CompletedDate is null" can no
            // longer tell a first pass apart from a retake of an already-completed course -
            // and this flag is the only thing stopping the certificate being re-sent on every
            // subsequent passing attempt.
            bool justCompleted = passed && assignment.CompletedDate is null;

            if (justCompleted)
            {
                assignment.CompletedDate = DateTime.UtcNow;
            }

            await ctx.SaveChangesAsync();

            if (justCompleted)
            {
                await SendCertificateEmailSafeAsync(ctx, assignment, requestingUserId);
            }

            return Result<QuizGradeResult>.Ok(new QuizGradeResult(scorePercent, passed, attemptNumber, questionResults));
        }
        catch (Exception ex)
        {
            return Result<QuizGradeResult>.Fail($"Failed to submit quiz attempt: {ex.Message}");
        }
    }

    // Mirrors CourseService.GetCourseAsync's read rule: a non-Admin may act on a course in
    // their own location, or on one another location in the same company has shared with them.
    // Kept here rather than shared so the assignment service does not take a dependency on
    // CourseService just for a three-line predicate.
    private static bool IsCourseInScope(Course course, LocationScope scope) =>
        scope.IsAdmin
        || course.LocationId == scope.LocationId
        || (course.IsShared && course.Location is not null && course.Location.CompanyId == scope.CompanyId);

    private static DateTime? NormalizeDueDate(DateTime? dueDate) =>
        dueDate.HasValue ? DateTime.SpecifyKind(dueDate.Value.Date.AddDays(1).AddTicks(-1), DateTimeKind.Utc) : null;

    public async Task<Result<List<CourseAssignment>>> GetAssignmentsForCourseAsync(Guid courseId, LocationScope scope)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<CourseAssignment> assignments = await ctx.CourseAssignments
                .AsNoTracking()
                .TagWith("Active assignments of the course with attempts, within the viewer's location scope")
                .TagWithCallSite()
                .Where(x => x.CourseId == courseId && x.IsActive && (scope.IsAdmin || x.LocationId == scope.LocationId))
                .Include(x => x.Attempts)
                .OrderBy(x => x.AssignedDate)
                .ToListAsync();

            return Result<List<CourseAssignment>>.Ok(assignments);
        }
        catch (Exception ex)
        {
            return Result<List<CourseAssignment>>.Fail($"Failed to retrieve assignments: {ex.Message}");
        }
    }

    public async Task<Result<BulkAssignResult>> AssignCourseToUsersAsync(Guid courseId, List<string> userIds, string? assignedByUserId, DateTime? dueDate, LocationScope scope, bool sendAssignedEmail = true)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Course? course = await ctx.Courses
                .AsNoTracking()
                .TagWith("Active course with its location, for assigning it to several users")
                .TagWithCallSite()
                .Include(x => x.Location)
                .FirstOrDefaultAsync(x => x.Id == courseId && x.IsActive);

            if (course is null)
            {
                return Result<BulkAssignResult>.Fail("Course not found.");
            }

            if (!IsCourseInScope(course, scope))
            {
                return Result<BulkAssignResult>.Fail("You do not have access to this course.");
            }

            DateTime? normalizedDueDate = NormalizeDueDate(dueDate);
            List<string> distinctUserIds = [.. userIds.Distinct()];

            int? assignmentLocationId;
            List<string> eligibleUserIds = distinctUserIds;

            if (scope.IsAdmin)
            {
                assignmentLocationId = course.LocationId;
            }
            else
            {
                HashSet<string> membersOfScope = (await ctx.UserLocationMemberships
                    .TagWith("Which of the chosen users work at the manager's location, for bulk assigning")
                    .TagWithCallSite()
                    .Where(x => x.LocationId == scope.LocationId && distinctUserIds.Contains(x.UserId))
                    .Select(x => x.UserId)
                    .ToListAsync())
                    .ToHashSet();

                eligibleUserIds = [.. distinctUserIds.Where(membersOfScope.Contains)];
                assignmentLocationId = scope.LocationId;
            }

            HashSet<string> alreadyAssignedUserIds = (await ctx.CourseAssignments
                .TagWith("Chosen users who already have this course open, so bulk assigning skips them")
                .TagWithCallSite()
                .Where(x => x.CourseId == courseId && x.IsActive && x.CompletedDate == null && eligibleUserIds.Contains(x.UserId))
                .Select(x => x.UserId)
                .ToListAsync())
                .ToHashSet();

            int assignedCount = 0;
            List<CourseAssignment> newAssignments = [];

            // userIds are sourced from GetAllUsersAsync (individual picks) or
            // GetUsersInRoleAsync (role members) by the caller - both already
            // resolve to real Identity users, so no per-user existence check here.
            foreach (string userId in eligibleUserIds)
            {
                if (alreadyAssignedUserIds.Contains(userId))
                {
                    continue;
                }

                CourseAssignment newAssignment = new()
                {
                    Id = Guid.NewGuid(),
                    CourseId = courseId,
                    UserId = userId,
                    AssignedByUserId = assignedByUserId,
                    AssignedDate = DateTime.UtcNow,
                    DueDate = normalizedDueDate,
                    IsActive = true,
                    LocationId = assignmentLocationId
                };

                ctx.CourseAssignments.Add(newAssignment);
                newAssignments.Add(newAssignment);

                assignedCount++;
            }

            await ctx.SaveChangesAsync();

            if (sendAssignedEmail)
            {
                foreach (CourseAssignment newAssignment in newAssignments)
                {
                    await SendAssignedEmailSafeAsync(ctx, newAssignment, course.Name);
                }
            }

            // Two distinct reasons a requested user ends up unassigned, reported separately so
            // the caller can explain the shortfall: already had the course (a duplicate, counted
            // against the eligible set) versus filtered out for not being in the acting
            // manager's location at all. Folding the second into the first - or dropping it, as
            // this previously did - makes the totals silently fail to add up for the user.
            int skippedOutsideLocationCount = distinctUserIds.Count - eligibleUserIds.Count;

            return Result<BulkAssignResult>.Ok(new BulkAssignResult(
                assignedCount, eligibleUserIds.Count - assignedCount, skippedOutsideLocationCount));
        }
        catch (Exception ex)
        {
            return Result<BulkAssignResult>.Fail($"Failed to bulk assign course: {ex.Message}");
        }
    }

    public async Task<Result<CourseAssignment>> UpdateAssignmentDueDateAsync(Guid assignmentId, DateTime? newDueDate)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? assignment = await ctx.CourseAssignments.TagWith("The active assignment whose due date is being changed").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == assignmentId && x.IsActive);

            if (assignment is null)
            {
                return Result<CourseAssignment>.Fail("Assignment not found.");
            }

            DateTime? normalizedNewDueDate = NormalizeDueDate(newDueDate);

            if (normalizedNewDueDate != assignment.DueDate)
            {
                assignment.DueSoonReminderSentDate = null;
            }

            assignment.DueDate = normalizedNewDueDate;

            await ctx.SaveChangesAsync();

            return Result<CourseAssignment>.Ok(assignment);
        }
        catch (Exception ex)
        {
            return Result<CourseAssignment>.Fail($"Failed to update due date: {ex.Message}");
        }
    }

    public async Task<Result<bool>> UnassignAsync(Guid assignmentId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? assignment = await ctx.CourseAssignments.TagWith("The assignment to unassign").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == assignmentId);

            if (assignment is null)
            {
                return Result<bool>.Fail("Assignment not found.");
            }

            assignment.IsActive = false;

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to unassign course: {ex.Message}");
        }
    }

    public async Task<Result<int>> UnassignAllForUserAsync(string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<CourseAssignment> assignments = await ctx.CourseAssignments
                .TagWith("All of the user's active assignments, to unassign them")
                .TagWithCallSite()
                .Where(x => x.UserId == userId && x.IsActive)
                .ToListAsync();

            foreach (CourseAssignment assignment in assignments)
            {
                assignment.IsActive = false;
            }

            await ctx.SaveChangesAsync();

            return Result<int>.Ok(assignments.Count);
        }
        catch (Exception ex)
        {
            return Result<int>.Fail($"Failed to unassign courses for user: {ex.Message}");
        }
    }

    public async Task<Result<List<CourseAssignment>>> GetAssignmentsDueForRecurrenceAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // Only the newest assignment per (course, user) can start another cycle, and it has
            // to be active and completed. All of that is expressed in SQL, so this returns a
            // handful of rows rather than every assignment ever made for every recurring course
            // (which was then grouped and filtered in memory, twice a day, forever).
            List<CourseAssignment> candidates = await ctx.CourseAssignments
                .AsNoTracking()
                .TagWith("Completed assignments of active recurring courses with no newer cycle, for the recurrence job")
                .TagWithCallSite()
                .Include(x => x.Course)
                .Where(x => x.Course!.RecurrenceMonths != null && x.Course.IsActive
                    && x.IsActive
                    && x.CompletedDate != null
                    && !ctx.CourseAssignments.Any(newer =>
                        newer.CourseId == x.CourseId
                        && newer.UserId == x.UserId
                        && newer.AssignedDate > x.AssignedDate))
                .ToListAsync();

            DateTime utcNow = DateTime.UtcNow;

            // AddMonths with a per-row month count has no SQL translation; the set is small by now.
            List<CourseAssignment> dueAssignments = [.. candidates
                .Where(latest => latest.CompletedDate!.Value.AddMonths(latest.Course!.RecurrenceMonths!.Value) <= utcNow)];

            return Result<List<CourseAssignment>>.Ok(dueAssignments);
        }
        catch (Exception ex)
        {
            return Result<List<CourseAssignment>>.Fail($"Failed to retrieve assignments due for recurrence: {ex.Message}");
        }
    }

    public async Task<Result<CourseAssignment>> ProcessRecurrenceCycleAsync(Guid previousAssignmentId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? previous = await ctx.CourseAssignments
                .TagWith("The previous assignment with its course, to start its next recurrence cycle")
                .TagWithCallSite()
                .Include(x => x.Course)
                .FirstOrDefaultAsync(x => x.Id == previousAssignmentId);

            if (previous is null || previous.Course is null)
            {
                return Result<CourseAssignment>.Fail("Assignment not found.");
            }

            if (!previous.IsActive || !previous.Course.IsActive || previous.Course.RecurrenceMonths is null
                || !previous.CompletedDate.HasValue
                || previous.CompletedDate.Value.AddMonths(previous.Course.RecurrenceMonths.Value) > DateTime.UtcNow)
            {
                return Result<CourseAssignment>.Fail("This assignment is no longer due for a recurrence cycle.");
            }

            bool hasNewerCycle = await ctx.CourseAssignments
                .TagWith("Whether a newer cycle already exists for this user and course")
                .TagWithCallSite()
                .AnyAsync(x => x.CourseId == previous.CourseId && x.UserId == previous.UserId && x.AssignedDate > previous.AssignedDate);

            if (hasNewerCycle)
            {
                return Result<CourseAssignment>.Fail("A newer cycle already exists for this course and user.");
            }

            CourseAssignment newCycle = new()
            {
                Id = Guid.NewGuid(),
                CourseId = previous.CourseId,
                UserId = previous.UserId,
                AssignedByUserId = null,
                AssignedDate = DateTime.UtcNow,
                DueDate = null,
                IsActive = true,
                LocationId = previous.LocationId
            };

            ctx.CourseAssignments.Add(newCycle);
            await ctx.SaveChangesAsync();

            return Result<CourseAssignment>.Ok(newCycle);
        }
        catch (Exception ex)
        {
            return Result<CourseAssignment>.Fail($"Failed to process recurrence cycle: {ex.Message}");
        }
    }

    public async Task<Result<List<CourseAssignment>>> GetAssignmentsDueSoonAsync(int daysThreshold)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            DateTime utcNow = DateTime.UtcNow;
            DateTime threshold = utcNow.AddDays(daysThreshold);

            List<CourseAssignment> dueSoon = await ctx.CourseAssignments
                .AsNoTracking()
                .TagWith("Unfinished assignments due soon that have had no reminder, for the due soon reminders")
                .TagWithCallSite()
                .Include(x => x.Course)
                .Where(x => x.IsActive && x.CompletedDate == null && x.DueSoonReminderSentDate == null
                    && x.DueDate != null && x.DueDate > utcNow && x.DueDate <= threshold)
                .ToListAsync();

            return Result<List<CourseAssignment>>.Ok(dueSoon);
        }
        catch (Exception ex)
        {
            return Result<List<CourseAssignment>>.Fail($"Failed to retrieve assignments due soon: {ex.Message}");
        }
    }

    public async Task<Result<bool>> MarkDueSoonReminderSentAsync(Guid assignmentId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? assignment = await ctx.CourseAssignments.TagWith("The assignment to mark as reminded").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == assignmentId);

            if (assignment is null)
            {
                return Result<bool>.Fail("Assignment not found.");
            }

            assignment.DueSoonReminderSentDate = DateTime.UtcNow;

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to mark due-soon reminder as sent: {ex.Message}");
        }
    }

    // Best-effort: an email failure must never fail the assignment itself, matching the
    // swallow-and-log precedent in SecurityService's auto-assign-on-creation loop. Uses the
    // caller's still-open ctx to look up the user rather than opening a new one.
    private async Task SendAssignedEmailSafeAsync(ApplicationDbContext ctx, CourseAssignment assignment, string courseName)
    {
        try
        {
            UserProfile? user = await ctx.Users.AsNoTracking().TagWith("The assignee, for the assigned email").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == assignment.UserId);

            if (user is null)
            {
                return;
            }

            string trainingUrl = $"{_emailOptions.Value.PublicBaseUrl.TrimEnd('/')}/training/{assignment.Id}";

            TrainingBranding branding = await _brandingResolver.ResolveAsync(
                assignment.UserId, assignment.LocationId, assignment.Course?.LocationId);

            string accentColorHex = branding.AccentColorHex;
            string? logoUrl = BuildLogoUrl(branding);

            Result<bool> emailResult = await _emailService.SendTrainingAssignedEmailAsync(
                user, courseName, assignment.DueDate, trainingUrl, logoUrl, accentColorHex);

            if (!emailResult.IsSuccess)
            {
                _logger.LogWarning("Failed to send training-assigned email for assignment {AssignmentId}: {Error}",
                    assignment.Id, emailResult.Error);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error sending training-assigned email for assignment {AssignmentId}", assignment.Id);
        }
    }

    // Same best-effort contract as SendAssignedEmailSafeAsync above, for the same reason:
    // a learner who has just passed their quiz must get their result back regardless of
    // whether the PDF rendered or the mail provider was reachable. Returns void so there is
    // no failure for the caller to accidentally propagate.
    private async Task SendCertificateEmailSafeAsync(ApplicationDbContext ctx, CourseAssignment assignment, string requestingUserId)
    {
        try
        {
            UserProfile? user = await ctx.Users.AsNoTracking().TagWith("The assignee, for the certificate email").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == assignment.UserId);

            if (user is null)
            {
                return;
            }

            Result<byte[]> certificateResult = await _certificateService.GenerateCertificatePdfAsync(assignment.Id, requestingUserId);

            if (!certificateResult.IsSuccess || certificateResult.Data is null)
            {
                _logger.LogWarning("Failed to generate completion certificate for assignment {AssignmentId}: {Error}",
                    assignment.Id, certificateResult.Error);

                return;
            }

            TrainingBranding branding = await _brandingResolver.ResolveAsync(
                assignment.UserId, assignment.LocationId, assignment.Course?.LocationId);

            string accentColorHex = branding.AccentColorHex;
            string? logoUrl = BuildLogoUrl(branding);

            Result<bool> emailResult = await _emailService.SendCourseCompletionCertificateEmailAsync(
                user, assignment.Course?.Name ?? "your course", certificateResult.Data, logoUrl, accentColorHex);

            if (!emailResult.IsSuccess)
            {
                _logger.LogWarning("Failed to send completion certificate email for assignment {AssignmentId}: {Error}",
                    assignment.Id, emailResult.Error);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error sending completion certificate for assignment {AssignmentId}", assignment.Id);
        }
    }

    private string? BuildLogoUrl(TrainingBranding branding) => EmailBranding.LogoUrl(_emailOptions.Value, branding);

    public async Task<Result<List<Guid>>> GetReachedSectionIdsAsync(Guid assignmentId, string requestingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            string? ownerId = await ctx.CourseAssignments
                .AsNoTracking()
                .TagWith("Owner of an active assignment, before reading how far they have got in it")
                .TagWithCallSite()
                .Where(x => x.Id == assignmentId && x.IsActive)
                .Select(x => x.UserId)
                .FirstOrDefaultAsync();

            if (ownerId is null)
            {
                return Result<List<Guid>>.Fail("Assignment not found.");
            }

            if (ownerId != requestingUserId)
            {
                return Result<List<Guid>>.Fail("You do not have access to this assignment.");
            }

            List<Guid> sectionIds = await ctx.CourseSectionProgresses
                .AsNoTracking()
                .TagWith("Sections of one assignment the person has opened, to resume the course")
                .TagWithCallSite()
                .Where(x => x.AssignmentId == assignmentId)
                .Select(x => x.SectionId)
                .Distinct()
                .ToListAsync();

            return Result<List<Guid>>.Ok(sectionIds);
        }
        catch (Exception ex)
        {
            return Result<List<Guid>>.Fail($"Failed to read course progress: {ex.Message}");
        }
    }

    public async Task<Result<bool>> RecordSectionTransitionAsync(Guid assignmentId, string requestingUserId, Guid? departedSectionId, Guid? arrivedSectionId, DateTime transitionTimeUtc)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            CourseAssignment? assignment = await ctx.CourseAssignments.TagWith("The active assignment to record a section change on").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == assignmentId && x.IsActive);

            if (assignment is null)
            {
                return Result<bool>.Fail("Assignment not found.");
            }

            if (assignment.UserId != requestingUserId)
            {
                return Result<bool>.Fail("You do not have access to this assignment.");
            }

            // Reading a finished course again isn't training time: nothing is recorded for it.
            if (assignment.CompletedDate is not null)
            {
                return Result<bool>.Ok(true);
            }

            if (departedSectionId.HasValue)
            {
                CourseSectionProgress? departedProgress = await ctx.CourseSectionProgresses
                    .TagWith("Progress row of the section the person just left")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.AssignmentId == assignmentId && x.SectionId == departedSectionId.Value);

                if (departedProgress is null)
                {
                    ctx.CourseSectionProgresses.Add(new CourseSectionProgress
                    {
                        Id = Guid.NewGuid(),
                        AssignmentId = assignmentId,
                        SectionId = departedSectionId.Value,
                        EnteredDate = transitionTimeUtc,
                        LeftDate = transitionTimeUtc
                    });
                }
                else if (departedProgress.LeftDate is null)
                {
                    // Only the first departure counts. A section can be departed more than
                    // once (learner goes back into it and leaves again) - re-stamping LeftDate
                    // on a later departure would fold whatever happened in between (e.g. a
                    // failed quiz attempt) into this section's recorded duration.
                    departedProgress.LeftDate = transitionTimeUtc;
                }
            }

            if (arrivedSectionId.HasValue)
            {
                CourseSectionProgress? arrivedProgress = await ctx.CourseSectionProgresses
                    .TagWith("Progress row of the section the person arrived at, if they have opened it before")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.AssignmentId == assignmentId && x.SectionId == arrivedSectionId.Value);

                if (arrivedProgress is not null && arrivedProgress.LeftDate is null)
                {
                    // Opened before and never left: they closed the course on this section and have
                    // come back to it (every move inside the player records the leaving first). The
                    // clock starts again now, or the time away would count as time spent reading.
                    arrivedProgress.EnteredDate = transitionTimeUtc;
                }
                else if (arrivedProgress is null)
                {
                    ctx.CourseSectionProgresses.Add(new CourseSectionProgress
                    {
                        Id = Guid.NewGuid(),
                        AssignmentId = assignmentId,
                        SectionId = arrivedSectionId.Value,
                        EnteredDate = transitionTimeUtc
                    });
                }
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to record section transition: {ex.Message}");
        }
    }

    public async Task<Result<CourseTimingSummary>> GetCourseTimingSummaryAsync(Guid courseId, LocationScope scope)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<CourseAssignment> assignments = await ctx.CourseAssignments
                .AsNoTracking()
                .TagWith("Completed assignments of the course in the viewer's scope, for timing averages")
                .TagWithCallSite()
                .Where(x => x.CourseId == courseId && x.StartedDate != null && x.CompletedDate != null && (scope.IsAdmin || x.LocationId == scope.LocationId))
                .ToListAsync();


            List<CourseSection> sections = await ctx.CourseSections
                .AsNoTracking()
                .TagWith("Sections of the course, for the timing summary")
                .TagWithCallSite()
                .Where(x => x.CourseId == courseId)
                .ToListAsync();

            List<CourseSectionProgress> progressRows = await ctx.CourseSectionProgresses
                .AsNoTracking()
                .TagWith("Section progress rows already left, for per-section timings")
                .TagWithCallSite()
                .Include(x => x.Assignment)
                .Where(x => x.Assignment!.CourseId == courseId && x.LeftDate != null && (scope.IsAdmin || x.Assignment!.LocationId == scope.LocationId))
                .ToListAsync();

            // The time spent in the sections, averaged over the completed assignments that have any.
            // Not the gap between starting and finishing: a course read over two days isn't a day long.
            HashSet<Guid> completedAssignmentIds = [.. assignments.Select(x => x.Id)];
            List<double> totalsPerAssignment = [.. progressRows
                .Where(x => completedAssignmentIds.Contains(x.AssignmentId))
                .GroupBy(x => x.AssignmentId)
                .Select(rows => rows.Sum(x => (x.LeftDate!.Value - x.EnteredDate).TotalMinutes))];
            double? averageTotalMinutes = totalsPerAssignment.Count == 0 ? null : totalsPerAssignment.Average();

            List<SectionTimingSummary> sectionSummaries = [.. sections
                .Select(section =>
                {
                    List<CourseSectionProgress> sectionRows = [.. progressRows.Where(x => x.SectionId == section.Id)];

                    return new SectionTimingSummary(
                        section.Id,
                        section.Title,
                        sectionRows.Count == 0 ? 0 : sectionRows.Average(x => (x.LeftDate!.Value - x.EnteredDate).TotalMinutes),
                        sectionRows.Count);
                })
                .Where(x => x.SampleCount > 0)];

            return Result<CourseTimingSummary>.Ok(new CourseTimingSummary(averageTotalMinutes, assignments.Count, sectionSummaries));
        }
        catch (Exception ex)
        {
            return Result<CourseTimingSummary>.Fail($"Failed to retrieve course timing summary: {ex.Message}");
        }
    }

    public async Task<Result<List<AssignmentSectionTiming>>> GetSectionTimingsForAssignmentAsync(Guid assignmentId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<CourseSectionProgress> progressRows = await ctx.CourseSectionProgresses
                .AsNoTracking()
                .TagWith("Section progress rows of one assignment with their sections, for its timings")
                .TagWithCallSite()
                .Include(x => x.Section)
                .Where(x => x.AssignmentId == assignmentId)
                .OrderBy(x => x.EnteredDate)
                .ToListAsync();

            List<AssignmentSectionTiming> timings = [.. progressRows.Select(x => new AssignmentSectionTiming(
                x.SectionId,
                x.Section?.Title ?? "(deleted section)",
                x.EnteredDate,
                x.LeftDate,
                x.LeftDate.HasValue ? (x.LeftDate.Value - x.EnteredDate).TotalMinutes : null))];

            return Result<List<AssignmentSectionTiming>>.Ok(timings);
        }
        catch (Exception ex)
        {
            return Result<List<AssignmentSectionTiming>>.Fail($"Failed to retrieve section timings: {ex.Message}");
        }
    }
}
