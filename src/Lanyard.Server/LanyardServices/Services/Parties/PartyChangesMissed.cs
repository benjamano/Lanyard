using System.Globalization;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

/// <summary>What to say about one group of boxes. Changed names the boxes, for a shorter message.</summary>
public sealed record PartyChangeMissed(PartyDetails Details, string Changed, string Text);

/// <summary>
/// What someone else has changed on a booking that the person saving has changed too, so that saving would
/// lose theirs. Said once: saving again with Seen, in place of the booking as it was opened, keeps mine.
/// </summary>
public sealed record PartyChangesMissed(IReadOnlyList<PartyChangeMissed> Messages, PartyBooking Seen)
{
    private static readonly CultureInfo _uk = CultureInfo.GetCultureInfo("en-GB");

    private sealed record Box(PartyDetails Details, string Name, Func<PartyBooking, object?> Value, Func<PartyBooking, string?> Text)
    {
        /// <summary>What it's called on a private hire, when that's different.</summary>
        public string? HireName { get; init; }

        public string NameOn(PartyBooking booking) => booking.IsPrivateHire && HireName is not null ? HireName : Name;
    }

    private static readonly Box[] _boxes =
    [
        new(PartyDetails.Place, "the location", x => x.LocationId, x => x.Location?.GetDisplayName()),
        new(PartyDetails.Place, "the date", x => RotaTime.LocalDate(x.StartUtc), x => RotaTime.LocalDate(x.StartUtc).ToString("dddd d MMMM", _uk)),
        new(PartyDetails.Place, "the arrival time", x => Time(x.StartUtc), x => Time(x.StartUtc)),
        new(PartyDetails.Place, "the finish time", x => Time(x.EndUtc), x => Time(x.EndUtc)),
        new(PartyDetails.Place, "the laser tag time", x => Time(x.LaserTagTimeUtc), x => Time(x.LaserTagTimeUtc)),
        new(PartyDetails.Place, "the eating time", x => Time(x.EatTimeUtc), x => Time(x.EatTimeUtc)),
        new(PartyDetails.Place, "the room", PartyBookingMerge.ChosenRoom, x => x.TakesWholeVenue ? "Whole venue" : x.Room),
        new(PartyDetails.Kind, "the booking", x => x.HireKind, x => x.HireKind is null ? "Kids' party" : x.DisplayName),
        new(PartyDetails.Kind, "the party type", x => x.PartyType, x => x.PartyType),
        new(PartyDetails.Kind, "the child’s name", x => x.ChildName, x => x.ChildName),
        new(PartyDetails.Kind, "the child’s age", x => x.ChildAgeTurning, x => x.ChildAgeTurning?.ToString(_uk)),
        new(PartyDetails.Guests, "the number of children", x => x.ExpectedChildren, x => x.ExpectedChildren.ToString(_uk)) { HireName = "the number of guests" },
        new(PartyDetails.Guests, "the number of adults", x => x.ExpectedAdults, x => x.ExpectedAdults?.ToString(_uk)),
        new(PartyDetails.Contact, "the contact’s name", x => x.ContactName, x => x.ContactName),
        new(PartyDetails.Contact, "the phone number", x => x.ContactPhone, x => x.ContactPhone),
        new(PartyDetails.Contact, "the email address", x => x.ContactEmail, x => x.ContactEmail),
        new(PartyDetails.Price, "the total price", x => x.TotalPrice, x => Money(x.TotalPrice)),
        new(PartyDetails.Price, "the deposit", x => x.DepositAmount, x => Money(x.DepositAmount)),
        new(PartyDetails.PaymentNotes, "the payment notes", x => x.PaymentNotes, x => x.PaymentNotes),
        new(PartyDetails.Food, "the food", x => x.MenuType, x => x.MenuType == PartyMenuType.Hot ? "Hot food" : "Cold food"),
        new(PartyDetails.Host, "the host", x => x.PartyHostUserId, x => x.PartyHostUserId is null ? null : x.PartyHost?.GetName() ?? "someone else"),
        new(PartyDetails.Allergies, "the allergies", x => x.AllergyNotes, x => x.AllergyNotes),
        new(PartyDetails.Notes, "the notes", x => x.Notes, x => x.Notes)
    ];

    private const PartyDetails FreeText = PartyDetails.PaymentNotes | PartyDetails.Allergies | PartyDetails.Notes;

    /// <param name="mine">The form, with the UpdateDate it was opened at.</param>
    /// <param name="seen">The booking as the person saving last saw it: as it was opened, or the last Seen.</param>
    /// <param name="latest">The booking as it is now, with its location and host.</param>
    /// <param name="parentConfirmedUtc">Once the parent has confirmed since it was opened, a save that changes their answers is refused, with its own message.</param>
    /// <param name="on">What's on the form being saved.</param>
    public static PartyChangesMissed Find(PartyBooking mine, PartyBooking seen, PartyBooking latest, DateTime? parentConfirmedUtc, PartyDetails on = PartyDetails.All)
    {
        (PartyBooking merged, PartyDetails both) = PartyBookingMerge.Merge(mine, seen, latest);
        both &= on;

        if (both == PartyDetails.None
            || ((on & (PartyDetails.Guests | PartyDetails.Allergies)) != PartyDetails.None
                && parentConfirmedUtc > (mine.UpdateDate ?? DateTime.MinValue) && PartyBookingMerge.ChangesParentsAnswers(merged, latest)))
        {
            return new([], seen);
        }

        (PartyBooking my, PartyBooking was, PartyBooking now) = PartyBookingMerge.ToCompare(mine, seen, latest);

        List<PartyChangeMissed> messages = [.. _boxes
            .Where(x => both.HasFlag(x.Details) && !Equals(x.Value(now), x.Value(was)) && !Equals(x.Value(now), x.Value(my)))
            // Becoming a hire empties the child's boxes, which goes without saying.
            .Where(x => x.Details != PartyDetails.Kind || !now.IsPrivateHire || x.Name == "the booking")
            .GroupBy(x => x.Details)
            .Select(x => Say(x.Key, [.. x], now))];

        return new(messages, messages.Count == 0 ? seen : PartyBookingMerge.Take(both, latest, seen));
    }

    private static PartyChangeMissed Say(PartyDetails details, List<Box> boxes, PartyBooking now)
    {
        List<string> changed = [.. boxes.Where(x => !IsEmpty(x, now)).Select(x => $"{x.NameOn(now)} to “{x.Text(now)!.Trim()}”")];
        List<string> cleared = [.. boxes.Where(x => IsEmpty(x, now)).Select(x => x.NameOn(now))];

        string what = string.Join(" and ", new[]
        {
            changed.Count == 0 ? null : $"changed {List(changed)}",
            cleared.Count == 0 ? null : $"cleared {List(cleared)}"
        }.Where(x => x is not null));

        string then = changed.Count > 0 && FreeText.HasFlag(details) ? "Add what’s missing to yours, then save again." : "Check yours, then save again.";

        return new(details, List([.. boxes.Select(x => x.NameOn(now))]), $"Someone else has {what} since you opened this. {then}");
    }

    private static bool IsEmpty(Box box, PartyBooking booking) => string.IsNullOrWhiteSpace(box.Text(booking));

    /// <summary>"a", "a and b" or "a, b and c".</summary>
    public static string List(IReadOnlyList<string> items) =>
        items.Count < 2 ? string.Concat(items) : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";

    private static string? Time(DateTime? utc) => utc is DateTime at ? RotaTime.LocalTime(at).ToString("HH:mm", CultureInfo.InvariantCulture) : null;

    private static string? Money(decimal? amount) => amount is decimal pounds ? "£" + pounds.ToString("0.00", CultureInfo.InvariantCulture) : null;
}
