using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App.Extensions;

public static class CourseAssignmentDisplayExtensions
{
    public static string GetStatusLabel(this CourseAssignment assignment) => assignment.GetStatus() switch
    {
        CourseAssignmentStatus.NotStarted => "Not started",
        CourseAssignmentStatus.InProgress => "In progress",
        CourseAssignmentStatus.Completed => "Completed",
        CourseAssignmentStatus.Overdue => "Overdue",
        _ => "Unknown"
    };

    // The line under someone's name: "Passed 14 Nov, 95%", "Due 12 Jan, last score 40%", "No due date".
    public static string Summary(this CourseAssignment assignment)
    {
        if (assignment.CompletedDate is DateTime completed)
        {
            CourseQuizAttempt? pass = assignment.Attempts.Where(x => x.Passed).OrderByDescending(x => x.AttemptNumber).FirstOrDefault();

            return pass is null ? $"Completed {Date(RotaTime.ToVenueLocal(completed))}" : $"Passed {Date(RotaTime.ToVenueLocal(completed))}, {pass.ScorePercent}%";
        }

        CourseQuizAttempt? latest = assignment.Attempts.OrderByDescending(x => x.AttemptNumber).FirstOrDefault();
        string due = assignment.DueDate is DateTime date ? $"Due {Date(date)}" : "No due date";

        return latest is null ? due : $"{due}, last score {latest.ScorePercent}%";
    }

    // A due date is saved as the end of its day in UTC, so it isn't moved to venue time, which in summer is
    // already the next day. Anything else is.
    private static string Date(DateTime date)
    {
        return date.ToString(date.Year == RotaTime.Today(DateTime.UtcNow).Year ? "d MMM" : "d MMM yyyy", RotaDisplayExtensions.Uk);
    }

    public static BadgeColor GetStatusColor(this CourseAssignment assignment) => assignment.GetStatus() switch
    {
        CourseAssignmentStatus.NotStarted => BadgeColor.Subtle,
        CourseAssignmentStatus.InProgress => BadgeColor.Informative,
        CourseAssignmentStatus.Completed => BadgeColor.Success,
        CourseAssignmentStatus.Overdue => BadgeColor.Danger,
        _ => BadgeColor.Subtle
    };
}
