using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Features;

// InAllOn: whether a location's "All on" button switches it on too. Off for a feature that needs
// something checked first, so it's only ever switched on by itself.
public record CompanyFeatureInfo(CompanyFeature Feature, string Name, string Description, bool InAllOn = true);

// Display text for each feature row on the Companies & Locations page, and the name used in the
// "not available" message a blocked page shows. Every CompanyFeature member must be listed here
// (CompanyFeatureCatalogTests checks it), or it gets no switch and can't be turned off.
public static class CompanyFeatureCatalog
{
    public static IReadOnlyList<CompanyFeatureInfo> All { get; } =
    [
        new(CompanyFeature.StaffScheduling, "Shift management",
            "Rota builder, My shifts, open shifts and swaps, time off, timesheets and clock-in terminals."),
        new(CompanyFeature.Training, "Training",
            "Courses, My training, the training dashboard and the My training widget."),
        new(CompanyFeature.Chat, "Chat",
            "Staff chat, channels and chat moderation."),
        new(CompanyFeature.Onboarding, "Onboarding",
            "Onboarding emails and staff document types."),
        new(CompanyFeature.Announcements, "Announcements",
            "The Announcements page and widget."),
        new(CompanyFeature.Insights, "Insights",
            "Busy hours against staffing: games, players, clocked and rota hours by hour of the week."),
        new(CompanyFeature.Parties, "Parties",
            "Party bookings, deposits and the documents printed for each party."),
        new(CompanyFeature.AudioClips, "Audio clips",
            "Short recordings played over the kiosk music, clip schedules and the Play audio clip automation action."),
        new(CompanyFeature.OperationsAlerts, "Operations alerts",
            "One list of kiosk, automation and staff problems for Admins and Managers, with the Operations alerts widget."),
        new(CompanyFeature.Checklists, "Checklists",
            "Opening, closing and other checklists staff tick off on their phone or the clock-in terminal, with today's and past results for managers. Needs shift management."),
        new(CompanyFeature.PhoneResults, "Phone results",
            "A code on the Arena screen after each laser game, which opens that game's scores on a phone. Needs the location's privacy check first.",
            InAllOn: false),
        new(CompanyFeature.PartyPages, "Party pages",
            "A private page where the parent confirms numbers and allergies, and an invitation for their guests. Needs Parties.",
            InAllOn: false)
    ];

    // The module a dashboard widget belongs to, or null for widgets every company gets.
    // ComplianceSummary is deliberately null: it spans Training and Onboarding, so it hides each of
    // its sections itself rather than the whole widget disappearing for want of one module.
    public static CompanyFeature? ForWidget(WidgetType type) => type switch
    {
        WidgetType.MyTraining => CompanyFeature.Training,
        WidgetType.MyShifts or WidgetType.WhoIsOnToday or WidgetType.PendingTimeOff => CompanyFeature.StaffScheduling,
        WidgetType.Announcements => CompanyFeature.Announcements,
        WidgetType.DemandStaffing => CompanyFeature.Insights,
        WidgetType.WhatsOnToday or WidgetType.PartyDay => CompanyFeature.Parties,
        WidgetType.OperationsAlerts => CompanyFeature.OperationsAlerts,
        WidgetType.ChecklistsToday or WidgetType.Checklist => CompanyFeature.Checklists,
        WidgetType.AudioClipSoundboard => CompanyFeature.AudioClips,
        _ => null
    };

    public static CompanyFeatureInfo Get(CompanyFeature feature) =>
        All.FirstOrDefault(x => x.Feature == feature) ?? new(feature, feature.ToString(), string.Empty);
}
