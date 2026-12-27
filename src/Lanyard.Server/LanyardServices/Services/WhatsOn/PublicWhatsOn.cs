using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.WhatsOn;

namespace Lanyard.Application.Services.WhatsOn;

// A day as a screen nobody is signed in to may have it: the time, the kind of party and the room,
// plus the day's head counts. Not whose party it is, even where the company lets shows name the
// birthday child: customers can read these screens. The one exception is showNames, for a kiosk
// somebody has said only staff can see: it adds the child's first name and nothing else, never the
// surname, the age, who booked or how to reach them. WhatsOnService decides when a kiosk may have it.
// Built field by field rather than copied, so anything added to WhatsOnItem later stays off public
// screens until somebody puts it here.
public static class PublicWhatsOn
{
    public static WhatsOnDay For(WhatsOnDay day, bool showNames = false) => new(
        day.Date,
        day.Items.Select(x => ToPublic(x, showNames)).ToList(),
        [],
        WhatsOnTotals.Empty with { Items = day.Totals.Items, Children = day.Totals.Children })
    {
        StaffCount = day.StaffCount,
        IsPublic = true
    };

    private static WhatsOnItem ToPublic(WhatsOnItem item, bool showNames)
    {
        string? type = string.IsNullOrWhiteSpace(item.Subtitle) ? null : item.Subtitle.Trim();
        string title = item.CountsGuests ? "Private hire"
            : (showNames ? PartyScreen.FirstName(item.ChildName) : null) ?? type ?? "Party";

        return new WhatsOnItem
        {
            Kind = item.Kind,
            Id = item.Id,
            Title = title,
            ShortTitle = title,
            Subtitle = type,
            StartUtc = item.StartUtc,
            EndUtc = item.EndUtc,
            CountsGuests = item.CountsGuests,
            Room = item.Room,
            IsProvisional = item.IsProvisional,
            IsCancelled = item.IsCancelled
        };
    }
}
