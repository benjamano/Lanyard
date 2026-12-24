using System.Diagnostics.CodeAnalysis;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Scheduling;

namespace Lanyard.App.Components.Rota;

// Which of the suggestions learned from the past rota are to be saved. Everything new or changed is
// ticked to start with, so what's kept is what has been unticked: that still holds when the same
// template is learned again from a different number of weeks.
public sealed class LearnedChoices
{
    private readonly HashSet<string> _unticked = [];

    public TemplateLearningResult? Result { get; set; }

    public IEnumerable<LearnedTemplate> ChosenTemplates => Result?.Templates.Where(IsChosen) ?? [];

    public IEnumerable<LearnedHireStaffing> ChosenStaffing => Result?.HireStaffing.Where(IsChosen) ?? [];

    public int ChosenCount => ChosenTemplates.Count() + ChosenStaffing.Count();

    // Something was unticked that would be ticked again on coming back to the page.
    public bool IsEdited => Result is not null && ChosenCount != Result.Suggestions;

    // What's saved already can't be chosen: there's nothing left to save.
    public static bool CanChoose(LearnedTemplate template) => template.Status != LearnedStatus.Same;

    public static bool CanChoose(LearnedHireStaffing staffing) => !staffing.AlreadySet;

    public bool IsChosen(LearnedTemplate template) => CanChoose(template) && !_unticked.Contains(template.Key);

    public bool IsChosen(LearnedHireStaffing staffing) => CanChoose(staffing) && !_unticked.Contains(staffing.Key);

    public void Choose(LearnedTemplate template, bool on) => Choose(template.Key, on);

    public void Choose(LearnedHireStaffing staffing, bool on) => Choose(staffing.Key, on);

    public string Summary
    {
        get
        {
            int templates = ChosenTemplates.Count();
            int staffing = ChosenStaffing.Count();
            string hires = $"{staffing} private hire {(staffing == 1 ? "rule" : "rules")}";

            return (templates, staffing) switch
            {
                (0, 0) => "Nothing chosen",
                (0, _) => $"{hires} chosen",
                (_, 0) => $"{Templates(templates)} chosen",
                _ => $"{Templates(templates)} and {hires} chosen"
            };
        }
    }

    // "Every Monday", or "7 of 8 Mondays".
    public static string HowOften(LearnedLine line, DayOfWeek day)
    {
        string name = RotaFormat.Uk.DateTimeFormat.GetDayName(day);

        return line.DaysSeen >= line.DaysOpen ? $"Every {name}" : $"{line.DaysSeen} of {line.DaysOpen} {name}s";
    }

    // One answer for the whole template, when its positions all ran on the same days.
    public static bool RunsTogether(LearnedTemplate template, [NotNullWhen(true)] out string? howOften)
    {
        List<string> each = [.. template.Lines.Select(x => HowOften(x, template.DayOfWeek)).Distinct()];
        howOften = each.Count == 1 ? each[0] : null;

        return howOften is not null;
    }

    private static string Templates(int count) => $"{count} {(count == 1 ? "template" : "templates")}";

    private void Choose(string key, bool on)
    {
        if (on)
        {
            _unticked.Remove(key);
        }
        else
        {
            _unticked.Add(key);
        }
    }
}
