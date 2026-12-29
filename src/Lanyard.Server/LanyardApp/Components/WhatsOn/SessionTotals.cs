using Lanyard.Infrastructure.DTO.WhatsOn;

namespace Lanyard.App.Components.WhatsOn;

// How many are booked into some sessions together. Adults is null when any of them doesn't say: adding up
// the rest would look like everybody.
public sealed record SessionTotals(int Children, int? Adults, int Bookings)
{
    public static SessionTotals Of(IEnumerable<WhatsOnSession> sessions)
    {
        List<WhatsOnSession> booked = [.. sessions.Where(x => x.Bookings > 0)];

        return new SessionTotals(booked.Sum(x => x.Children), booked.All(x => x.Adults is not null) ? booked.Sum(x => x.Adults ?? 0) : null, booked.Sum(x => x.Bookings));
    }

    public int Booked => Children + (Adults ?? 0);

    // What Booked counts, to go after the number: "booked", or "children booked" without the adults.
    public string Noun => NounFor(Children, Adults);

    public static string NounFor(int children, int? adults) => adults is not null ? "booked" : children == 1 ? "child booked" : "children booked";
}
