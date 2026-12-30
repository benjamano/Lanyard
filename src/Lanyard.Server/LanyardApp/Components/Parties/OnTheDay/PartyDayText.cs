using System.Globalization;
using Lanyard.App.Components.WhatsOn;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.App.Components.Parties.OnTheDay;

public enum PartyDayView
{
    List,
    Timeline
}

// The words Party day's list, timeline and open party share.
public static class PartyDayText
{
    // What's due: "Food".
    public static string Name(PartyDayStepKind step) => step switch
    {
        PartyDayStepKind.Arrival => "Arrival",
        PartyDayStepKind.LaserTag => "Laser tag",
        PartyDayStepKind.Food => "Food",
        PartyDayStepKind.Finish => "Finish",
        _ => "Clear room"
    };

    // What the button that marks it says: "Food out".
    public static string Done(PartyDayStepKind step) => step switch
    {
        PartyDayStepKind.Arrival => "Arrived",
        PartyDayStepKind.LaserTag => "Started",
        PartyDayStepKind.Food => "Food out",
        PartyDayStepKind.Finish => "Left",
        _ => "Room ready"
    };

    // The same away from its button, where "Started" alone wouldn't say what did.
    public static string DoneLong(PartyDayStepKind step) => step == PartyDayStepKind.LaserTag ? "Laser tag started" : Done(step);

    // "Oscar" from "Oscar, 9".
    public static string FirstName(PartyDayParty party) => party.IsPrivateHire ? party.ShortTitle : party.ShortTitle.Split(',')[0];

    // "Oscar is due (Party room 2) at 14:00", or when it needs the room if that's later than it arrives.
    public static string Clash(PartyDayParty next) => next.RoomFromUtc > next.StartUtc
        ? $"{FirstName(next)} needs {next.Place} at {RotaFormat.LocalTime(next.NeedsRoomUtc)}"
        : $"{FirstName(next)} is due ({next.Place}) at {RotaFormat.LocalTime(next.NeedsRoomUtc)}";

    public static string People(PartyDayParty party) => party.IsPrivateHire
        ? WhatsOnFormat.Plural(party.Guests, "guest", "guests")
        : WhatsOnFormat.Plural(party.Guests, "child", "children");

    public static string Meals(PartyDayParty party) => party.MenuType is PartyMenuType menu
        ? $"{party.Guests} {(menu == PartyMenuType.Cold ? "cold" : "hot")} {(party.Guests == 1 ? "meal" : "meals")}"
        : People(party);

    // "Party room 2, 12 hot meals, Ellie T".
    public static string Line(PartyDayParty party, PartyDayStepKind step) =>
        $"{party.Place}, {(step == PartyDayStepKind.Food ? Meals(party) : People(party))}, {party.HostName ?? "no host"}";

    // The main button stands out once it's nearly time to press it.
    public static bool IsDue(PartyDayStepView step, DateTime nowUtc) => step.MinutesLate(nowUtc) >= -10;

    public static string Tel(string phone) => $"tel:{phone.Replace(" ", "")}";

    public static string Css(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
