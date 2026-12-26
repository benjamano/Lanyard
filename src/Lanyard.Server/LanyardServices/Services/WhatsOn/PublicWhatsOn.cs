using Lanyard.Infrastructure.DTO.WhatsOn;

namespace Lanyard.Application.Services.WhatsOn;

// A day as a screen nobody is signed in to may have it: the time, the kind of party and the room,
// plus the day's head counts. Built field by field rather than copied, so anything added to
// WhatsOnItem later stays off public screens until somebody puts it here.
public static class PublicWhatsOn
{
    public static WhatsOnDay For(WhatsOnDay day, bool showNames) => new(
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
        string kind = item.CountsGuests ? "Private hire" : "Party";
        string? type = string.IsNullOrWhiteSpace(item.Subtitle) ? null : item.Subtitle.Trim();

        // A hire has no birthday child; who booked it never shows.
        string? name = showNames && !item.CountsGuests ? item.ChildFirstName : null;
        string unnamed = item.CountsGuests ? kind : type ?? kind;

        return new WhatsOnItem
        {
            Kind = item.Kind,
            Id = item.Id,
            Title = name is null ? unnamed : item.ChildAge is int turning ? $"{name}, turning {turning}" : name,
            ShortTitle = name is null ? unnamed : item.ChildAge is int age ? $"{name}, {age}" : name,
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
