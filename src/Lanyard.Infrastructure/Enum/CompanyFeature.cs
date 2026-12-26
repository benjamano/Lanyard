namespace Lanyard.Infrastructure.Enum;

// A paid-for module a platform admin switches on per location (Manage > Companies & Locations).
// Stored as its int value in LocationFeatureSetting.Feature, so never renumber an existing member.
// A new member starts switched off at every location (no row means off). If existing venues should
// keep getting what it covers, add a migration that switches it on for them.
public enum CompanyFeature
{
    // Courses, My Training, the training dashboard and the My Training widget.
    Training = 1,

    // Rota, My Shifts, open shifts, time off, timesheets and clock-in terminals.
    StaffScheduling = 2,

    // Staff chat, channels and chat moderation.
    Chat = 3,

    // Onboarding emails and staff document types.
    Onboarding = 4,

    // The Announcements page and widget.
    Announcements = 5,

    // Demand and staffing insights: the Insights page and its dashboard widget.
    Insights = 6,

    // Party bookings and the documents printed for each party.
    Parties = 7,

    // Audio clips played over the kiosk music: the Audio Clips page, clip schedules and the
    // Play Audio Clip automation action.
    AudioClips = 8,

    // 9 is kept for Policies (open PR #284 still says 8, which AudioClips took).

    // The Operations alerts page and widget: kiosk, automation and staff problems in one list.
    OperationsAlerts = 10,

    // Opening, closing and other location checklists: the setup and today/history pages, ticking
    // tasks on a phone or the clock-in terminal, missed-checklist alerts and the Checklists widget.
    // Also needs StaffScheduling, whose rota decides who can tick.
    Checklists = 11,

    // Laser tag results on players' phones: the QR code on the Arena screen and the page it opens.
    // Players are mostly children, so a location's privacy check comes before switching it on. The
    // seeders and the "All on" button leave it off for that reason.
    PhoneResults = 12,

    // A party's parent page and guest invitation, opened from a private link. They show a child's
    // first name and collect allergies, so they're only ever switched on by themselves. Also needs
    // Parties.
    PartyPages = 13
}
