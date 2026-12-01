using Microsoft.AspNetCore.Identity;
using System.Data;

namespace Lanyard.Infrastructure.Models
{
    public class UserProfile : IdentityUser
    {
        public string? FirstName { get; set; }
        public string? LastName { get; set; }

        public string? PreferredCulture { get; set; }

        // Deliberately not an EF relationship. Dashboards are soft-deleted (IsActive = false)
        // rather than removed, so a real FK buys nothing here, and an id pointing at a
        // deactivated dashboard is an expected state the home page falls back from - not a
        // referential-integrity error.
        public Guid? DefaultDashboardId { get; set; }

        // Distinguishes "I have deliberately chosen the standard home page" from "I have not
        // chosen anything", which a null DefaultDashboardId on its own cannot express. Without
        // it, an organisation-wide default dashboard would be inescapable.
        public bool UseStandardHomePage { get; set; }

        // Off: chat push notifications say "New message from Tom" without the text, for anyone
        // whose lock screen others can see.
        public bool ShowMessagePreviews { get; set; } = true;

        // Personal opt-out from the company's seasonal decorations (snow, pumpkins).
        public bool ShowSeasonalThemes { get; set; } = true;

        // When the person asked, from Account Management, for their account to be deleted (the
        // app stores require apps to offer this). An Admin approves it, which runs the GDPR erase,
        // or declines it, which clears this. See AccountDeletionService.
        public DateTime? AccountDeletionRequestedUtc { get; set; }

        public DateTime? InvitedDate { get; set; }
        public DateTime? PasswordSetDate { get; set; }

        // The occasional "how would you rate Lanyard?" prompt: when it last appeared (shown,
        // dismissed or answered), and whether they've asked never to see it again.
        public DateTime? FeedbackPromptLastUtc { get; set; }
        public bool FeedbackPromptOptOut { get; set; }
        // Set the first time the user finishes or skips the course player walkthrough. Until then
        // it starts by itself on every course they open, so a new starter sees it on their very
        // first course whichever device they use.
        public DateTime? CourseWalkthroughCompletedDate { get; set; }

        public string GetName()
        {
            return FirstName + " " + LastName;
        }

        // Emails address people by first name - a username is an internal handle and reads
        // oddly in a sentence ("Hi jdoe,"). Falls back through full name then username so a
        // user with no first name still gets a sensible greeting rather than a blank one.
        public string GetGreetingName()
        {
            if (!string.IsNullOrWhiteSpace(FirstName))
            {
                return FirstName.Trim();
            }

            string fullName = GetName().Trim();

            return !string.IsNullOrWhiteSpace(fullName)
                ? fullName
                : UserName ?? Email ?? "there";
        }
    }

    public class ApplicationRole : IdentityRole
    {
        public required string CreatedByUserId { get; set; }
        public virtual UserProfile? CreatedByUser { get; set; }

        public DateTime CreateDate { get; set; }

        public bool IsActive { get; set; } = true;
    }
}
