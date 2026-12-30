using Lanyard.App.Components.WhatsOn;
using Lanyard.App.Extensions;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.App.Components.Parties.Diary;

// The words the diary, its week and its list share.
public static class PartyDiaryText
{
    // "Party room 2" is "Room 2" at the top of a phone's narrow column.
    public static string ShortRoom(string room)
    {
        const string prefix = "Party ";

        return room.Length > prefix.Length && room.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? char.ToUpperInvariant(room[prefix.Length]) + room[(prefix.Length + 1)..]
            : room;
    }

    // "4 – 10 Jan", "28 Dec – 3 Jan". The month as "MMM" or "MMMM".
    public static string WeekLabel(DateOnly start, string month)
    {
        DateOnly end = start.AddDays(6);

        return start.Month == end.Month
            ? $"{start.Day} – {end.ToString($"d {month}", RotaFormat.Uk)}"
            : $"{start.ToString($"d {month}", RotaFormat.Uk)} – {end.ToString($"d {month}", RotaFormat.Uk)}";
    }

    // "14 children" / "28 guests".
    public static string People(WhatsOnItem item) => item.CountsGuests
        ? WhatsOnFormat.Plural(item.Children, "guest", "guests")
        : WhatsOnFormat.Plural(item.Children, "child", "children");

    // "£166 to pay", or null when it's all paid or no price was given.
    public static string? ToPay(WhatsOnItem item) =>
        item.PaymentStatus != PartyPaymentStatus.PaidInFull && item.BalanceDue is decimal due and > 0 ? $"{Money(due)} to pay" : null;

    // Whole pounds without the pence: "£166", "£166.50".
    public static string Money(decimal amount) =>
        amount == decimal.Truncate(amount) ? amount.ToString("C0", RotaFormat.Uk) : PartyDisplayExtensions.Money(amount);

    // "Leo and Isla overlap in Party room 2 from 14:00 to 14:30".
    public static (string Who, string Where) Clash(PartyDiaryLayout.Clash clash)
    {
        string where = clash.Room is null ? "while the whole venue is hired" : $"in {clash.Room}";

        return ($"{FirstName(clash.First)} and {FirstName(clash.Second)} overlap",
            $"{where} from {RotaFormat.LocalTime(clash.FromUtc)} to {RotaFormat.LocalTime(clash.ToUtc)}");
    }

    // "No room is free for Leo from 11:30 to 13:30", "No room is big enough for Leo (52 children)" or
    // "Party Room 1 is too small for Leo (30 children)" when that's the only room its rule has.
    public static (string Who, string Why) NeedsRoom(WhatsOnItem item) =>
        item.NoRoomIsBigEnough ? ($"No room is big enough for {FirstName(item)}", $"({WhatsOnFormat.Children(item.Children, item.CountsGuests)})")
        : item.RoomsTooSmall.Count > 0 ? ($"{List(item.RoomsTooSmall)} {(item.RoomsTooSmall.Count == 1 ? "is" : "are")} too small for {FirstName(item)}", $"({WhatsOnFormat.Children(item.Children, item.CountsGuests)})")
        : ($"No room is free for {FirstName(item)}", $"from {RotaFormat.LocalTime(item.InRoomFromUtc)} to {RotaFormat.LocalTime(item.InRoomUntilUtc)}");

    // "52 children, no room is big enough", or null when its size isn't why it has no room.
    public static string? TooBig(PartyNeedingRoom party) =>
        party.NoRoomIsBigEnough ? $"{WhatsOnFormat.Children(party.Children, party.CountsGuests)}, no room is big enough"
        : party.TooBigFor.Count > 0 ? $"{WhatsOnFormat.Children(party.Children, party.CountsGuests)}, too big for {List(party.TooBigFor)}"
        : null;

    private static string List(IReadOnlyList<string> names) =>
        names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.SkipLast(1))} and {names[^1]}";

    // "Leo" from "Leo, 7": the age would make the sentence hard to follow.
    private static string FirstName(WhatsOnItem item) => item.CountsGuests
        ? item.ShortTitle ?? item.Title
        : (item.ShortTitle ?? item.Title).Split(',')[0];

    // A date box reports "0002-01-16" on the way to 2027, which is a date but not one anybody means.
    public static DateOnly? ParseDay(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", out DateOnly date) && date.Year is >= 2000 and < 2100 ? date : null;
}
