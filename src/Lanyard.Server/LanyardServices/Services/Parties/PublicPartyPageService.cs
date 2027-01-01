using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

// Reads as the system, not as whoever is signed in: a member of staff who opens their own child's
// invitation from another company should see it like anyone else. So every query is held to one token.
//
// Nothing here may put a token, a name or an allergy in the log.
public class PublicPartyPageService(
    ISystemDbContextFactory factory,
    IPartyScheduleProvider partySchedule,
    IPartyDayEventBus events,
    IPartyRoomAssigner roomAssigner,
    TimeProvider timeProvider,
    ILogger<PublicPartyPageService> logger) : IPublicPartyPageService
{
    private const string ParentUserId = "parent-page";
    private const string Closed = "Changes have closed.";

    private sealed record Found(PartyParentLink Link, PartyBooking Party, PartyPageVenue Venue, PartyLocationSettings Settings);

    private DateTime NowUtc => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<Result<PartyPageView<ParentPartyPage>>> GetParentPageAsync(string token)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (Found? found, PartyPageVenue? venue) = await FindAsync(ctx, token, isInvitation: false);

            return Result<PartyPageView<ParentPartyPage>>.Ok(new(found is null ? null : ToPage(found), venue));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load a party's parent page");

            return Result<PartyPageView<ParentPartyPage>>.Fail("Failed to load the party page.");
        }
    }

    public async Task<Result<PartyPageView<PartyInvitation>>> GetInvitationAsync(string token)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (Found? found, PartyPageVenue? venue) = await FindAsync(ctx, token, isInvitation: true);

            return Result<PartyPageView<PartyInvitation>>.Ok(new(
                found is null ? null : new PartyInvitation(
                    found.Venue, FirstName(found.Party), found.Party.StartUtc, found.Party.EndUtc, found.Settings.WhatToBring, found.Party.UpdateDate ?? found.Party.CreateDate),
                venue));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load a party invitation");

            return Result<PartyPageView<PartyInvitation>>.Fail("Failed to load the invitation.");
        }
    }

    public async Task<Result<bool>> ConfirmAsync(string token, ParentAnswers answers)
    {
        try
        {
            return await PartySaves.RetryAsync(async () =>
            {
                await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
                (Found? found, _) = await FindAsync(ctx, token, isInvitation: false);

                if (found is null || IsLocked(found))
                {
                    return Result<bool>.Fail(Closed);
                }

                (PartyParentLink link, PartyBooking party) = (found.Link, found.Party);

                if (PartyPageRules.Check(answers, link.AllergiesGiven) is string problem)
                {
                    return Result<bool>.Fail(problem);
                }

                DateTime now = NowUtc;

                if (link.ConfirmedUtc is null)
                {
                    (link.BookedChildren, link.BookedAdults) = (party.ExpectedChildren, party.ExpectedAdults);
                }

                string? allergies = PartyPageRules.CleanAllergies(answers.Allergies);

                // Yes with nothing typed is "the same as before": the page never shows what was given.
                if (answers.HasAllergies == false || allergies is not null)
                {
                    string? next = answers.HasAllergies == true ? allergies : null;
                    party.AllergyNotes = PartyPageRules.ReplaceParentAllergies(party.AllergyNotes, link.AllergyNotes, next);
                    link.AllergyNotes = next;
                    link.AllergiesGiven = next is not null;
                    link.AllergyConsentUtc = next is null ? null : now;
                }

                party.ExpectedChildren = answers.Children;
                party.ExpectedAdults = answers.Adults;
                party.UpdateDate = now;
                party.UpdateByUserId = ParentUserId;
                (link.ConfirmedChildren, link.ConfirmedAdults) = (answers.Children, answers.Adults);
                link.ConfirmedUtc = now;

                // More children may need a bigger room.
                await roomAssigner.SaveAsync(ctx, [new PartyRoomDays(party.LocationId, [RotaTime.LocalDate(party.StartUtc)])]);

                partySchedule.Invalidate(party.LocationId);
                events.Publish(party.LocationId);

                logger.LogInformation("The parent confirmed party {PartyBookingId}", party.Id);

                return Result<bool>.Ok(true);
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save a parent's answers");

            return Result<bool>.Fail("Your answers weren't saved. Try again.");
        }
    }

    // The venue comes back even when the party doesn't, so someone with an old link can ring them. An
    // unknown link, or one at a location with party pages off, gets nothing at all.
    private async Task<(Found? Found, PartyPageVenue? Venue)> FindAsync(ApplicationDbContext ctx, string token, bool isInvitation)
    {
        if (!PartyPageRules.IsToken(token))
        {
            return (null, null);
        }

        PartyParentLink? link = await ctx.PartyParentLinks
            .TagWith("The party a parent's or guest's link opens")
            .TagWithCallSite()
            .Include(x => x.PartyBooking)
            .FirstOrDefaultAsync(x => isInvitation ? x.InviteToken == token : x.ParentToken == token);

        if (link?.PartyBooking is not PartyBooking party || !await PartyPageService.IsOnAsync(ctx, party.LocationId))
        {
            return (null, null);
        }

        (PartyPageVenue? venue, PartyLocationSettings? settings) = await PartyPageService.VenueAsync(ctx, party.LocationId);

        if (venue is null || !link.IsActive || party.IsPrivateHire || party.Status != PartyBookingStatus.Booked || NowUtc >= PartyPageRules.LinksEndUtc(party.EndUtc))
        {
            return (null, venue);
        }

        return (new Found(link, party, venue, settings ?? new PartyLocationSettings { LocationId = party.LocationId }), venue);
    }

    private bool IsLocked(Found found) => NowUtc >= PartyPageRules.ChangesCloseUtc(found.Party.StartUtc, found.Settings.ParentChangesDaysBefore);

    private static string FirstName(PartyBooking party) => PartyScreen.FirstName(party.ChildName) ?? string.Empty;

    private ParentPartyPage ToPage(Found found)
    {
        PartyBooking party = found.Party;

        // Just Step sends no food time, so those parties eat when the location's parties usually do.
        DateTime? eat = party.EatTimeUtc
            ?? (found.Settings.EatTimeOffsetMinutes is int minutes && party.StartUtc.AddMinutes(minutes) < party.EndUtc ? party.StartUtc.AddMinutes(minutes) : null);

        return new ParentPartyPage(
            found.Venue, FirstName(party), party.StartUtc, party.EndUtc, party.LaserTagTimeUtc, eat, party.ExpectedChildren, party.ExpectedAdults,
            found.Link.ConfirmedUtc is not null, found.Link.AllergiesGiven,
            PartyPageRules.ChangesCloseUtc(party.StartUtc, found.Settings.ParentChangesDaysBefore), IsLocked(found), found.Link.InviteToken);
    }
}
