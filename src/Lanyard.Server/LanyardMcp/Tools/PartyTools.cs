using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PartyInfo(
    Guid Id, int LocationId, string Title, string Status, string Date, string StartTime, string EndTime, string? EatTime, string? LaserTagTime,
    string? PartyType, string? PrivateHireKind, string? ChildName, int? AgeTurning, string ContactName, string ContactPhone, string? ContactEmail,
    int Children, int? Adults, string? Room, [property: Description("Lanyard chose the room, rather than a person, and may move the party if the day's bookings change.")] bool RoomSetAutomatically, [property: Description("It has every room, and none of its own.")] bool WholeVenue, string Menu, string? HostUserId, string? HostName, [property: Description("Whether any are recorded. Agents can't read what they are: the person has to look in Lanyard.")] bool AllergiesGiven, string? Notes,
    decimal? TotalPrice, decimal? DepositAmount, string Payment, decimal? BalanceDue, string? PaymentNotes, string? ImportedFrom,
    [property: Description("Only from lanyard_parties_get. Unread or Read if the customer typed a request when they booked on Just Step Online, which may mention allergies. Agents can't read it: the person has to look in Lanyard.")] string? BookingRequest = null,
    [property: Description("Only from lanyard_parties_get. lanyard_parties_update needs it to replace recorded allergies.")] string? LastChanged = null);

public record PartyList(int LocationId, string From, string To, List<PartyInfo> Parties);

// The same roles as the Parties page. The services behind it also check the location.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Parties)]
public class PartyTools(IPartyBookingService parties, IPartyRequestService requests, AgentCaller caller)
{
    private const int MaxDays = 92;

    [McpServerTool(Name = "lanyard_parties_list", Title = "List parties", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Party bookings and private hires between two dates (inclusive, up to 92 days), earliest first.")]
    public async Task<PartyList> ListAsync(
        [Description("First day, yyyy-MM-dd.")] string from,
        [Description("Last day, yyyy-MM-dd. Leave out for just the first day.")] string? to = null,
        [Description("Include cancelled parties.")] bool includeCancelled = false,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        DateOnly first = AgentCaller.ParseDate(from, nameof(from));
        DateOnly last = to is null ? first : AgentCaller.ParseDate(to, nameof(to));

        if (last < first || last.DayNumber - first.DayNumber >= MaxDays)
        {
            throw new McpException($"Ask for up to {MaxDays} days, with the last day on or after the first.");
        }

        int location = await caller.ResolveLocationAsync(locationId);
        List<PartyBooking> bookings = AgentCaller.Unwrap(await parties.GetBookingsAsync(await caller.GetScopeAsync(), location, first, last, includeCancelled));

        return new PartyList(location, Date(first), Date(last), [.. bookings.Select(Describe)]);
    }

    [McpServerTool(Name = "lanyard_parties_get", Title = "Get a party", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One party booking by its id.")]
    public async Task<PartyInfo> GetAsync(Guid partyId)
    {
        PartyBooking booking = await LoadAsync(partyId);
        PartyRequestView? request = AgentCaller.Unwrap(await requests.GetAsync(await caller.GetScopeAsync(), partyId));

        // Changing a party doesn't answer with LastChanged: it would hide that someone else had changed it first.
        return Describe(booking) with { BookingRequest = request is null ? null : request.ReadUtc is null ? "Unread" : "Read", LastChanged = LastChanged(booking) };
    }

    [McpServerTool(Name = "lanyard_parties_options", Title = "Party types and rooms", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Party types and rooms already in use at a location. Use these spellings when adding a party.")]
    public async Task<PartyOptions> OptionsAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);

        return new PartyOptions(
            AgentCaller.Unwrap(await parties.GetPartyTypeSuggestionsAsync(await caller.GetScopeAsync(), location)),
            AgentCaller.Unwrap(await parties.GetRoomSuggestionsAsync(await caller.GetScopeAsync(), location)));
    }

    [McpServerTool(Name = "lanyard_parties_add", Title = "Add a party", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Books a child's party, or a private hire if privateHireKind is given. List the day first so you don't book the same party twice.")]
    public async Task<PartyInfo> AddAsync(
        [Description("yyyy-MM-dd")] string date,
        [Description("Arrival, HH:mm")] string startTime,
        [Description("Finish, HH:mm")] string endTime,
        [Description("The parent or guardian, or whoever booked the hire.")] string contactName,
        string contactPhone,
        [Description("Children coming, or guests for a private hire.")] int children,
        [Description("The birthday child. Needed unless this is a private hire.")] string? childName = null,
        int? ageTurning = null,
        [Description("For example Play. See lanyard_parties_options.")] string? partyType = null,
        [Description("PlayOnly, LaserTagAndPlay or LaserTagOnly. Leave out for a child's party.")] string? privateHireKind = null,
        string? contactEmail = null,
        int? adults = null,
        [Description("Has no effect when the location's room rules give the party the whole venue: check wholeVenue in the answer.")] string? room = null,
        [Description("Hot or Cold")] string menu = "Hot",
        [Description("HH:mm")] string? eatTime = null,
        [Description("HH:mm")] string? laserTagTime = null,
        [Description("Allergies and dietary needs go here, never in notes: these are deleted 30 days after the party.")] string? allergyNotes = null,
        string? notes = null,
        decimal? totalPrice = null,
        decimal? depositAmount = null,
        string? paymentNotes = null,
        [Description("User id of the member of staff hosting.")] string? hostUserId = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        DateOnly day = AgentCaller.ParseDate(date, nameof(date));

        PartyBooking booking = new()
        {
            // The service sets the company from the location.
            CompanyId = 0,
            LocationId = await caller.ResolveLocationAsync(locationId),
            StartUtc = At(day, startTime, nameof(startTime)),
            EndUtc = At(day, endTime, nameof(endTime)),
            EatTimeUtc = OptionalAt(day, eatTime, nameof(eatTime)),
            LaserTagTimeUtc = OptionalAt(day, laserTagTime, nameof(laserTagTime)),
            ContactName = contactName,
            ContactPhone = contactPhone,
            ContactEmail = contactEmail,
            ExpectedChildren = children,
            ExpectedAdults = adults,
            ChildName = childName ?? string.Empty,
            ChildAgeTurning = ageTurning,
            PartyType = partyType ?? string.Empty,
            HireKind = ParseHireKind(privateHireKind),
            Room = PartyRooms.Normalise(room),
            MenuType = AgentCaller.ParseEnum<PartyMenuType>(menu, nameof(menu)),
            AllergyNotes = allergyNotes,
            Notes = notes,
            TotalPrice = totalPrice,
            DepositAmount = depositAmount,
            PaymentNotes = paymentNotes,
            PartyHostUserId = hostUserId
        };

        return await SaveAsync(booking);
    }

    [McpServerTool(Name = "lanyard_parties_update", Title = "Change a party", Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a party booking. Only what you pass is changed; pass an empty string to clear an optional text or time, "
        + "and use clear for numbers. Moving the date keeps the times. Cancelling and payments have their own tools.")]
    public async Task<PartyInfo> UpdateAsync(
        Guid partyId,
        [Description("yyyy-MM-dd")] string? date = null,
        [Description("HH:mm")] string? startTime = null,
        [Description("HH:mm")] string? endTime = null,
        [Description("HH:mm")] string? eatTime = null,
        [Description("HH:mm")] string? laserTagTime = null,
        string? contactName = null,
        string? contactPhone = null,
        string? contactEmail = null,
        int? children = null,
        int? adults = null,
        string? childName = null,
        int? ageTurning = null,
        string? partyType = null,
        [Description("PlayOnly, LaserTagAndPlay or LaserTagOnly. An empty string makes it a child's party.")] string? privateHireKind = null,
        [Description("Has no effect when the location's room rules give the party the whole venue: check wholeVenue in the answer.")] string? room = null,
        [Description("Hot or Cold")] string? menu = null,
        [Description("Replaces everything recorded, which you can't read, so only pass this when the person gives the whole list, with lastChanged if allergiesGiven is true. An empty string clears it.")] string? allergyNotes = null,
        [Description("From lanyard_parties_get, when you read the party. Only for allergyNotes: if the party has changed since, nothing is saved and you're told.")] string? lastChanged = null,
        [Description("Adds an allergy or dietary need to what's already recorded.")] string? addAllergy = null,
        string? notes = null,
        decimal? totalPrice = null,
        decimal? depositAmount = null,
        string? paymentNotes = null,
        string? hostUserId = null,
        [Description("Numbers to remove: adults, ageTurning, totalPrice, depositAmount.")] PartyNumber[]? clear = null)
    {
        PartyBooking booking = await LoadAsync(partyId);
        PartyBooking opened = booking.Copy();
        DateOnly oldDay = RotaTime.LocalDate(booking.StartUtc);
        DateOnly day = date is null ? oldDay : AgentCaller.ParseDate(date, nameof(date));

        // Moved as local times, so 14:00 stays 14:00 across a clock change. An imported party can
        // finish after midnight, so each time also stays as many days after the start as it was.
        DateTime Moved(DateTime utc) => RotaTime.ToUtc(day.AddDays(RotaTime.LocalDate(utc).DayNumber - oldDay.DayNumber), RotaTime.LocalTime(utc));
        DateTime? MovedOptional(DateTime? utc) => utc is DateTime value ? Moved(value) : null;

        booking.StartUtc = startTime is null ? Moved(booking.StartUtc) : At(day, startTime, nameof(startTime));
        booking.EndUtc = endTime is null ? Moved(booking.EndUtc) : At(day, endTime, nameof(endTime));
        booking.EatTimeUtc = eatTime is null ? MovedOptional(booking.EatTimeUtc) : OptionalAt(day, eatTime, nameof(eatTime));
        booking.LaserTagTimeUtc = laserTagTime is null ? MovedOptional(booking.LaserTagTimeUtc) : OptionalAt(day, laserTagTime, nameof(laserTagTime));
        booking.ContactName = contactName ?? booking.ContactName;
        booking.ContactPhone = contactPhone ?? booking.ContactPhone;
        booking.ContactEmail = contactEmail ?? booking.ContactEmail;
        booking.ExpectedChildren = children ?? booking.ExpectedChildren;
        booking.ExpectedAdults = adults ?? booking.ExpectedAdults;
        booking.ChildName = childName ?? booking.ChildName;
        booking.ChildAgeTurning = ageTurning ?? booking.ChildAgeTurning;
        booking.PartyType = partyType ?? booking.PartyType;
        booking.HireKind = privateHireKind is null ? booking.HireKind : ParseHireKind(privateHireKind);
        (booking.Room, booking.RoomSource) = room is null ? (booking.Room, booking.RoomSource) : (PartyRooms.Normalise(room), PartyRoomSource.Person);
        booking.MenuType = menu is null ? booking.MenuType : AgentCaller.ParseEnum<PartyMenuType>(menu, nameof(menu));
        booking.AllergyNotes = ChangeAllergies(booking, allergyNotes, lastChanged, addAllergy);
        booking.Notes = notes ?? booking.Notes;
        booking.TotalPrice = totalPrice ?? booking.TotalPrice;
        booking.DepositAmount = depositAmount ?? booking.DepositAmount;
        booking.PaymentNotes = paymentNotes ?? booking.PaymentNotes;
        booking.PartyHostUserId = hostUserId ?? booking.PartyHostUserId;

        foreach (PartyNumber number in clear ?? [])
        {
            switch (number)
            {
                case PartyNumber.Adults: booking.ExpectedAdults = null; break;
                case PartyNumber.AgeTurning: booking.ChildAgeTurning = null; break;
                case PartyNumber.TotalPrice: booking.TotalPrice = null; break;
                case PartyNumber.DepositAmount: booking.DepositAmount = null; break;
            }
        }

        return await SaveAsync(booking, opened);
    }

    // The booking forms warn when saving would lose allergies someone else has changed. An agent can't be
    // shown them, so it has to have read the party since it last changed. It's refused even when the new
    // ones match what's recorded, or an agent could find out what they are by guessing.
    private static string? ChangeAllergies(PartyBooking booking, string? replacement, string? lastChanged, string? added)
    {
        if (replacement is not null)
        {
            string? problem = string.IsNullOrWhiteSpace(lastChanged)
                ? string.IsNullOrWhiteSpace(booking.AllergyNotes) ? null : "This party already has allergies recorded, and this would replace them."
                : lastChanged.Trim() == LastChanged(booking) ? null : "This party has been changed since you read it, by you or someone else, and its allergies may have been too.";

            if (problem is not null)
            {
                throw new McpException($"{problem} Nothing was saved. Tell the person, who can see the allergies in Lanyard. If they still want to replace them, read the party again and pass its lastChanged. To add one, use addAllergy.");
            }
        }

        return AddAllergy(replacement ?? booking.AllergyNotes, added);
    }

    // Adding the same one twice changes nothing, so an agent that tries again doesn't make it look like two children.
    private static string? AddAllergy(string? notes, string? added)
    {
        string[] recorded = Split(notes);
        string[] missing = [.. Split(added).Except(recorded, StringComparer.OrdinalIgnoreCase)];

        return missing.Length == 0 ? notes
            : recorded.Length == 0 ? string.Join("; ", missing)
            : $"{notes!.TrimEnd(' ', '\r', '\n', ';')}; {string.Join("; ", missing)}";

        static string[] Split(string? list) => (list ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string LastChanged(PartyBooking booking) => (booking.UpdateDate ?? booking.CreateDate).ToString("O", CultureInfo.InvariantCulture);

    [McpServerTool(Name = "lanyard_parties_set_cancelled", Title = "Cancel or reinstate a party", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Cancels a party, or reinstates a cancelled one. A cancelled party stays on record.")]
    public async Task<PartyInfo> SetCancelledAsync(Guid partyId, [Description("true to cancel, false to reinstate")] bool cancelled)
    {
        PartyBooking booking = await LoadAsync(partyId);

        // Saving again would re-run the staffing check for a change that didn't happen.
        if ((booking.Status == PartyBookingStatus.Cancelled) == cancelled)
        {
            return Describe(booking);
        }

        AgentCaller.Unwrap(await parties.SetCancelledAsync(await caller.GetScopeAsync(), partyId, cancelled, await caller.GetUserIdAsync()));

        return Describe(await LoadAsync(partyId));
    }

    [McpServerTool(Name = "lanyard_parties_set_payment", Title = "Record a party payment", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Records what has been paid. This only updates the record; it doesn't take or refund money.")]
    public async Task<PartyInfo> SetPaymentAsync(Guid partyId, [Description("Unpaid, DepositPaid or PaidInFull")] string status)
    {
        PartyPaymentStatus wanted = AgentCaller.ParseEnum<PartyPaymentStatus>(status, nameof(status));
        await LoadAsync(partyId);
        string userId = await caller.GetUserIdAsync();

        if (wanted == PartyPaymentStatus.PaidInFull)
        {
            AgentCaller.Unwrap(await parties.SetBalancePaidAsync(await caller.GetScopeAsync(), partyId, true, userId));
        }
        else
        {
            // Clearing the deposit clears the balance with it.
            if (wanted == PartyPaymentStatus.DepositPaid)
            {
                AgentCaller.Unwrap(await parties.SetBalancePaidAsync(await caller.GetScopeAsync(), partyId, false, userId));
            }

            AgentCaller.Unwrap(await parties.SetDepositPaidAsync(await caller.GetScopeAsync(), partyId, wanted == PartyPaymentStatus.DepositPaid, userId));
        }

        return Describe(await LoadAsync(partyId));
    }

    private async Task<PartyBooking> LoadAsync(Guid partyId) => AgentCaller.Unwrap(await parties.GetBookingAsync(await caller.GetScopeAsync(), partyId));

    // Read back, so the answer has the host's name and exactly what was stored.
    private async Task<PartyInfo> SaveAsync(PartyBooking booking, PartyBooking? opened = null)
    {
        Result<PartyBooking> result = await parties.SaveBookingAsync(await caller.GetScopeAsync(), booking, await caller.GetUserIdAsync(), opened);

        if (result.Error == PartyBookingService.ChangedMeanwhile)
        {
            throw new McpException($"{result.Error} Call lanyard_parties_get to see it as it is now, then try again.");
        }

        PartyBooking saved = AgentCaller.Unwrap(result);

        return Describe(await LoadAsync(saved.Id));
    }

    private static PrivateHireKind? ParseHireKind(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : AgentCaller.ParseEnum<PrivateHireKind>(value, "privateHireKind");

    private static DateTime At(DateOnly day, string time, string name) => RotaTime.ToUtc(day, AgentCaller.ParseTime(time, name));

    private static DateTime? OptionalAt(DateOnly day, string? time, string name) => string.IsNullOrWhiteSpace(time) ? null : At(day, time, name);

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd");

    private static string Time(DateTime utc) => RotaTime.LocalTime(utc).ToString("HH:mm");

    private static string? OptionalTime(DateTime? utc) => utc is DateTime value ? Time(value) : null;

    private static PartyInfo Describe(PartyBooking x) => new(
        x.Id, x.LocationId, x.DisplayName, x.Status.ToString(), Date(RotaTime.LocalDate(x.StartUtc)), Time(x.StartUtc), Time(x.EndUtc),
        OptionalTime(x.EatTimeUtc), OptionalTime(x.LaserTagTimeUtc), x.PartyType, x.HireKind?.ToString(), x.ChildName, x.ChildAgeTurning,
        x.ContactName, x.ContactPhone, x.ContactEmail, x.ExpectedChildren, x.ExpectedAdults, x.Room, x.HasAutomaticRoom, x.TakesWholeVenue, x.MenuType.ToString(), x.PartyHostUserId,
        x.PartyHost?.GetName(), x.AllergyNotes is not null, x.Notes, x.TotalPrice, x.DepositAmount, x.PaymentStatus.ToString(), x.BalanceDue, x.PaymentNotes, x.ExternalSource);
}

[JsonConverter(typeof(JsonStringEnumConverter<PartyNumber>))]
public enum PartyNumber
{
    [JsonStringEnumMemberName("adults")] Adults,
    [JsonStringEnumMemberName("ageTurning")] AgeTurning,
    [JsonStringEnumMemberName("totalPrice")] TotalPrice,
    [JsonStringEnumMemberName("depositAmount")] DepositAmount
}

public record PartyOptions(List<string> PartyTypes, List<string> Rooms);
