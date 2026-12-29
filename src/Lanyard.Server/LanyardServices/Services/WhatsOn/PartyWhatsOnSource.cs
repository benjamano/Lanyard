using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.WhatsOn;

// Party bookings (hand-entered and imported) as What's on entries.
public class PartyWhatsOnSource(IPartyBookingService partyBookingService, ICompanyFeatureService featureService, IPartyAutoRoomService? autoRooms = null) : IWhatsOnSource
{
    private readonly IPartyBookingService _partyBookingService = partyBookingService;
    private readonly ICompanyFeatureService _featureService = featureService;

    // Optional only so tests can leave it out.
    private readonly IPartyAutoRoomService? _autoRooms = autoRooms;

    public async Task<Result<List<WhatsOnItem>>> GetItemsAsync(LocationScope scope, int companyId, int locationId, DateOnly from, DateOnly to, bool includeCancelled)
    {
        if (!await _featureService.IsEnabledForLocationAsync(locationId, CompanyFeature.Parties))
        {
            return Result<List<WhatsOnItem>>.Ok([]);
        }

        Result<List<PartyBooking>> bookings = await _partyBookingService.GetBookingsAsync(scope, locationId, from, to, includeCancelled);

        if (!bookings.IsSuccess || bookings.Data is null)
        {
            return Result<List<WhatsOnItem>>.Fail($"Parties couldn't be loaded: {bookings.Error}");
        }

        // Without the rules the parties still show, as having their room the whole time.
        PartyRoomSetup? rooms = _autoRooms is null || bookings.Data.Count == 0 ? null : (await _autoRooms.GetSetupAsync(locationId)).Data;

        return Result<List<WhatsOnItem>>.Ok([.. bookings.Data.Select(x => ToItem(x, rooms))]);
    }

    public static WhatsOnItem ToItem(PartyBooking party) => ToItem(party, null);

    /// <summary>With the location's room rules, it also says when the party has its room and whether it still needs one.</summary>
    public static WhatsOnItem ToItem(PartyBooking party, PartyRoomSetup? rooms)
    {
        (DateTime StartUtc, DateTime EndUtc)? inRoom = rooms is null || party.TakesWholeVenue ? null : PartyRoomRules.RoomTimes(party, PartyRoomRules.RuleFor(party, rooms.Rules));
        bool needsRoom = rooms is not null && PartyRoomRules.NeedsRoom(party, rooms);
        List<string> tooSmall = needsRoom ? PartyRoomRules.TooBigFor(party, rooms!) : [];
        List<WhatsOnMarker> markers = [];

        if (party.EatTimeUtc is DateTime eat)
        {
            markers.Add(new WhatsOnMarker("Eat", eat));
        }

        if (party.LaserTagTimeUtc is DateTime laser)
        {
            markers.Add(new WhatsOnMarker("Laser", laser));
        }

        string title = party.IsPrivateHire
            ? string.IsNullOrWhiteSpace(party.ContactName) ? "Private hire" : $"Private hire · {party.ContactName}"
            : string.IsNullOrWhiteSpace(party.ChildName) ? "Party"
            : party.ChildAgeTurning is int age ? $"{party.ChildName}, turning {age}" : party.ChildName;

        string? subtitle = party.HireKind is PrivateHireKind kind
            ? kind.Label()
            : string.IsNullOrWhiteSpace(party.PartyType) ? null : party.PartyType;

        return new WhatsOnItem
        {
            Kind = WhatsOnKind.Party,
            Id = party.Id,
            Title = title,
            ShortTitle = party.IsPrivateHire
                ? string.IsNullOrWhiteSpace(party.ContactName) ? "Private hire" : party.ContactName
                : string.IsNullOrWhiteSpace(party.ChildName) ? "Party"
                : party.ChildAgeTurning is int turning ? $"{party.ChildName}, {turning}" : party.ChildName,
            ChildName = party.IsPrivateHire || string.IsNullOrWhiteSpace(party.ChildName) ? null : party.ChildName.Trim(),
            Subtitle = subtitle,
            Href = $"/manage/parties/{party.Id}",
            StartUtc = party.StartUtc,
            EndUtc = party.EndUtc,
            Markers = markers,
            Children = party.ExpectedChildren,
            Adults = party.ExpectedAdults,
            CountsGuests = party.IsPrivateHire,
            TakesWholeVenue = party.TakesWholeVenue,
            IsWholeVenueByRule = rooms is not null && party.TakesWholeVenue && PartyRoomRules.GivesWholeVenue(party.PartyType, party.HireKind, rooms.Rules),
            Room = string.IsNullOrWhiteSpace(party.Room) ? null : party.Room,
            RoomStartUtc = inRoom?.StartUtc,
            RoomEndUtc = inRoom?.EndUtc,
            NeedsRoom = needsRoom,
            RoomsTooSmall = tooSmall.Count > 0 && tooSmall.Count == PartyRoomRules.RuleFor(party, rooms!.Rules)!.Rooms.Count ? tooSmall : [],
            NoRoomIsBigEnough = needsRoom && PartyRoomRules.NoRoomIsBigEnough(party, rooms!),
            HostName = party.PartyHost is null ? null : RotaNames.For(party.PartyHost),
            AllergyNotes = string.IsNullOrWhiteSpace(party.AllergyNotes) ? null : party.AllergyNotes,
            IsProvisional = party.ExternalIsProvisional,
            IsCancelled = party.Status == PartyBookingStatus.Cancelled,
            PaymentStatus = party.PaymentStatus,
            BalanceDue = party.BalanceDue,
            // A private hire has no party food.
            MenuType = party.IsPrivateHire ? null : party.MenuType
        };
    }
}
