using System.Diagnostics.CodeAnalysis;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Scheduling;

namespace Lanyard.App.Components.Rota;

// Which of the suggestions learned from the past rota are to be saved. Everything new or changed is
// ticked to start with, so what's kept is what has been unticked, and that still holds when the same
// template is learned again from a different number of weeks.
public sealed class LearnedChoices
{
    // The templates unticked in the current result, by key.
    private readonly HashSet<string> _unticked = [];
    private readonly HashSet<string> _untickedStaffing = [];

    // Every template that has been unticked, in this result or an earlier one.
    private readonly List<LearnedTemplate> _refused = [];

    private TemplateLearningResult? _result;

    public TemplateLearningResult? Result
    {
        get => _result;
        set
        {
            _result = value;
            _unticked.Clear();

            foreach (LearnedTemplate template in value?.Templates ?? [])
            {
                if (_refused.Exists(x => IsSame(x, template)))
                {
                    _unticked.Add(template.Key);
                }
            }
        }
    }

    public IEnumerable<LearnedTemplate> ChosenTemplates => Result?.Templates.Where(IsChosen) ?? [];

    public IEnumerable<LearnedHireStaffing> ChosenStaffing => Result?.HireStaffing.Where(IsChosen) ?? [];

    public int ChosenCount => ChosenTemplates.Count() + ChosenStaffing.Count();

    // Something was unticked that would be ticked again on coming back to the page.
    public bool IsEdited => Result is not null && ChosenCount != Result.Suggestions;

    // What's saved already can't be chosen: there's nothing left to save.
    public static bool CanChoose(LearnedTemplate template) => template.Status != LearnedStatus.Same;

    public static bool CanChoose(LearnedHireStaffing staffing) => !staffing.AlreadySet;

    public bool IsChosen(LearnedTemplate template) => CanChoose(template) && !_unticked.Contains(template.Key);

    public bool IsChosen(LearnedHireStaffing staffing) => CanChoose(staffing) && !_untickedStaffing.Contains(staffing.Key);

    public void Choose(LearnedTemplate template, bool on)
    {
        if (on)
        {
            _unticked.Remove(template.Key);
            _refused.RemoveAll(x => IsSame(x, template));
        }
        else
        {
            _unticked.Add(template.Key);
            _refused.Add(template);
        }
    }

    public void Choose(LearnedHireStaffing staffing, bool on)
    {
        if (on)
        {
            _untickedStaffing.Remove(staffing.Key);
        }
        else
        {
            _untickedStaffing.Add(staffing.Key);
        }
    }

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

    // The learned times are the commonest in the weeks read, so they can move by a few minutes
    // when a different number of weeks is.
    private static bool IsSame(LearnedTemplate a, LearnedTemplate b) =>
        a.Key == b.Key
        || (a.ExistingTemplateId is Guid existing && existing == b.ExistingTemplateId)
        || (a.DayOfWeek == b.DayOfWeek && TemplateLearningRules.Near(a.StartTime, b.StartTime) && TemplateLearningRules.Near(a.EndTime, b.EndTime));

    private static string Templates(int count) => $"{count} {(count == 1 ? "template" : "templates")}";
}
