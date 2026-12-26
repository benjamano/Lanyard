namespace Lanyard.Infrastructure.DTO.Parties;

/// <summary>What a party's public pages say about the venue.</summary>
public sealed record PartyPageVenue(string Name, string? Phone, string? Address, string? ThemeColorHex);

/// <summary>A party as the parent's own link shows it. Never carries the allergies, only that some were given.</summary>
public sealed record ParentPartyPage(
    PartyPageVenue Venue,
    string FirstName,
    DateTime StartUtc,
    DateTime EndUtc,
    DateTime? LaserTagUtc,
    DateTime? EatUtc,
    int Children,
    int? Adults,
    bool IsConfirmed,
    bool AllergiesGiven,
    DateTime ChangesCloseUtc,
    bool IsLocked,
    string InviteToken);

/// <summary>A party as a guest's invitation shows it: no numbers, age or allergies.</summary>
public sealed record PartyInvitation(
    PartyPageVenue Venue,
    string FirstName,
    DateTime StartUtc,
    DateTime EndUtc,
    string? WhatToBring,
    DateTime UpdatedUtc);

/// <summary>
/// What a link opens. With no party the link doesn't work any more. Venue is then set only when the
/// link was real, so its holder can ring.
/// </summary>
public sealed record PartyPageView<T>(T? Party, PartyPageVenue? Venue) where T : class;

/// <summary>
/// A parent's answers. HasAllergies with no text keeps what they gave before; false takes their
/// allergies off again.
/// </summary>
public sealed record ParentAnswers(int Children, int Adults, bool? HasAllergies, string? Allergies, bool AgreesToUse);

/// <summary>What staff see about a party's link. Children and Adults are what the parent confirmed, not what's on the booking now.</summary>
public sealed record PartyLinkView(
    string ParentToken,
    string InviteToken,
    bool IsOpen,
    DateTime SentUtc,
    string? SentByName,
    DateTime? ConfirmedUtc,
    DateTime ChangesCloseUtc,
    bool IsLocked,
    int? Children,
    int? Adults,
    int? BookedChildren,
    int? BookedAdults,
    string? Allergies,
    bool AllergiesGiven);

/// <summary>The Parent page section of Party settings.</summary>
public sealed record PartyPageSettings(int ChangesDaysBefore, string? Phone, string? Address, string? WhatToBring);
