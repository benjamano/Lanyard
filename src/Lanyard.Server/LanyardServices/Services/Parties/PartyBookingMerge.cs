using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

/// <summary>What only makes sense together on a booking, so one person's half never joins another's.</summary>
[Flags]
public enum PartyDetails
{
    None = 0,

    /// <summary>Location, date, start and finish, laser tag and eating times, and a room someone chose.</summary>
    Place = 1,

    /// <summary>Party or hire, its type, and the child.</summary>
    Kind = 2,
    Guests = 4,
    Contact = 8,

    /// <summary>Total price and deposit.</summary>
    Price = 16,
    PaymentNotes = 32,
    Food = 64,
    Host = 128,
    Allergies = 256,
    Notes = 512,
    All = 1023
}

/// <summary>Puts one person's changes to a booking on top of what others have changed since they opened it.</summary>
public static class PartyBookingMerge
{
    private sealed record Part(PartyDetails Details, Func<PartyBooking, object?> Value, Action<PartyBooking, PartyBooking> Copy);

    private static readonly Part[] _parts =
    [
        new(PartyDetails.Place, x => (x.LocationId, x.StartUtc, x.EndUtc, x.EatTimeUtc, x.LaserTagTimeUtc, ChosenRoom(x)), (from, to) =>
        {
            (to.LocationId, to.CompanyId, to.StartUtc, to.EndUtc) = (from.LocationId, from.CompanyId, from.StartUtc, from.EndUtc);
            (to.EatTimeUtc, to.LaserTagTimeUtc, to.Room, to.RoomSource) = (from.EatTimeUtc, from.LaserTagTimeUtc, from.Room, from.RoomSource);
        }),
        new(PartyDetails.Kind, x => (x.HireKind, x.PartyType, x.ChildName, x.ChildAgeTurning),
            (from, to) => (to.HireKind, to.PartyType, to.ChildName, to.ChildAgeTurning) = (from.HireKind, from.PartyType, from.ChildName, from.ChildAgeTurning)),
        new(PartyDetails.Guests, x => (x.ExpectedChildren, x.ExpectedAdults), (from, to) => (to.ExpectedChildren, to.ExpectedAdults) = (from.ExpectedChildren, from.ExpectedAdults)),
        new(PartyDetails.Contact, x => (x.ContactName, x.ContactPhone, x.ContactEmail),
            (from, to) => (to.ContactName, to.ContactPhone, to.ContactEmail) = (from.ContactName, from.ContactPhone, from.ContactEmail)),
        new(PartyDetails.Price, x => (x.TotalPrice, x.DepositAmount), (from, to) => (to.TotalPrice, to.DepositAmount) = (from.TotalPrice, from.DepositAmount)),
        new(PartyDetails.PaymentNotes, x => x.PaymentNotes, (from, to) => to.PaymentNotes = from.PaymentNotes),
        new(PartyDetails.Food, x => x.MenuType, (from, to) => to.MenuType = from.MenuType),
        new(PartyDetails.Host, x => x.PartyHostUserId, (from, to) => to.PartyHostUserId = from.PartyHostUserId),
        new(PartyDetails.Allergies, x => x.AllergyNotes, (from, to) => to.AllergyNotes = from.AllergyNotes),
        new(PartyDetails.Notes, x => x.Notes, (from, to) => to.Notes = from.Notes)
    ];

    /// <summary>
    /// Mine, with latest's version of everything I haven't changed since opened. Both is what we each changed
    /// differently, where mine is the one in Merged.
    /// </summary>
    public static (PartyBooking Merged, PartyDetails Both) Merge(PartyBooking mine, PartyBooking opened, PartyBooking latest)
    {
        (PartyBooking my, PartyBooking was, PartyBooking now) = ToCompare(mine, opened, latest);
        PartyBooking merged = mine.Copy();
        PartyDetails both = PartyDetails.None;

        foreach (Part part in _parts)
        {
            (object? myValue, object? oldValue, object? newValue) = (part.Value(my), part.Value(was), part.Value(now));

            if (Equals(myValue, oldValue))
            {
                part.Copy(latest, merged);
            }
            else if (!Equals(newValue, oldValue) && !Equals(newValue, myValue))
            {
                both |= part.Details;
            }
        }

        // Neither of us chose the room, so it stays where Lanyard has it now.
        if (merged.LocationId == latest.LocationId && merged.RoomSource == PartyRoomSource.Automatic && latest.RoomSource == PartyRoomSource.Automatic)
        {
            merged.Room = latest.Room;
        }

        // A host works at one location, so one chosen since at the old location doesn't move with the party.
        if (merged.LocationId != latest.LocationId)
        {
            merged.PartyHostUserId = mine.PartyHostUserId;
        }

        return (merged, both);
    }

    // Lanyard moves a party between rooms by itself, which isn't anybody's change.
    public static string? ChosenRoom(PartyBooking booking)
    {
        string? room = PartyRooms.Normalise(booking.Room);

        return booking.RoomSource == PartyRoomSource.Person ? room ?? string.Empty
            : booking.RoomSource == PartyRoomSource.NotChosen ? room
            : null;
    }

    /// <summary>A copy of one booking with these details from another.</summary>
    public static PartyBooking Take(PartyDetails details, PartyBooking from, PartyBooking onto)
    {
        PartyBooking copy = onto.Copy();

        foreach (Part part in _parts.Where(x => details.HasFlag(x.Details)))
        {
            part.Copy(from, copy);
        }

        return copy;
    }

    /// <summary>Whether saving it would change the numbers or allergies, which a parent can answer on their page.</summary>
    public static bool ChangesParentsAnswers(PartyBooking saving, PartyBooking latest) =>
        saving.ExpectedChildren != latest.ExpectedChildren || saving.ExpectedAdults != latest.ExpectedAdults
            || !PartyBooking.SameAllergies(saving.AllergyNotes, latest.AllergyNotes);

    /// <summary>The three as they would be saved: a hire's form has no child or party type.</summary>
    internal static (PartyBooking My, PartyBooking Was, PartyBooking Now) ToCompare(PartyBooking mine, PartyBooking opened, PartyBooking latest)
    {
        (PartyBooking my, PartyBooking was, PartyBooking now) = (Tidy(mine), Tidy(opened), Tidy(latest));

        // Becoming a hire empties these, which isn't a change to when it is.
        foreach (PartyBooking hire in new[] { my, now }.Where(x => x.IsPrivateHire && !was.IsPrivateHire))
        {
            (hire.EatTimeUtc, hire.LaserTagTimeUtc) = (was.EatTimeUtc, was.LaserTagTimeUtc);
        }

        return (my, was, now);
    }

    private static PartyBooking Tidy(PartyBooking booking)
    {
        PartyBooking tidy = booking.Copy();
        PartyBookingService.Normalise(tidy);

        return tidy;
    }
}
