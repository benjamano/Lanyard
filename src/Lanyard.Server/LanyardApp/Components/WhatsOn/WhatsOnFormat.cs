using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.DTO.WhatsOn;

namespace Lanyard.App.Components.WhatsOn;

// Text shared by the What's on page, week grid and widget.
public static class WhatsOnFormat
{
    public static string TimeRange(this WhatsOnItem item) => RotaFormat.TimeRange(item.StartUtc, item.EndUtc);

    // "18 children · 6 adults" / "40 guests".
    public static string Headcount(this WhatsOnItem item)
    {
        string noun = item.CountsGuests
            ? item.Children == 1 ? "guest" : "guests"
            : item.Children == 1 ? "child" : "children";

        string people = $"{item.Children} {noun}";

        return item.Adults is int adults ? $"{people} · {adults} {(adults == 1 ? "adult" : "adults")}" : people;
    }

    // The line under an entry in the widget: "18 children · 6 adults, Party room 1", or on a public
    // screen "Play + Laser, Party room 1" without repeating a type that's already the title.
    public static string WidgetDetail(this WhatsOnItem item, bool isPublic)
    {
        string? first = isPublic ? item.Subtitle == item.Title ? null : item.Subtitle : item.Headcount();

        return string.Join(", ", new[] { first, item.Room }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    public static string Plural(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";
}
