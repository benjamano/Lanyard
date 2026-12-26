using System.Globalization;
using System.Text;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Lanyard.App.PartyPages;

// A party's parent page (/p/...) and its guest invitation (/i/...).
//
// Endpoints of their own rather than routed Blazor pages, like a shared laser game: plain HTML with no
// cookies or live connection, so they open quickly on any phone, and the form works without scripts.
//
// Anonymous on purpose: the random code in the address is what lets someone in. The parent's code can
// change the party's numbers and allergies until the deadline, so the address stays out of traces, logs
// and the Referer header. There is no antiforgery token because there's no cookie to ride on: a request
// without the code can't do anything.
public static class PartyPageEndpoints
{
    public const string RateLimitPolicy = "party-page";

    private const int MaxFormBytes = 16 * 1024;

    public static bool IsPartyPage(PathString path) => path.StartsWithSegments("/p") || path.StartsWithSegments("/i");

    public static void Map(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder pages = app.MapGroup(string.Empty).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);

        pages.MapGet(PartyPageRules.ParentPath("{token}"), GetParentPageAsync);
        pages.MapPost(PartyPageRules.ParentPath("{token}"), ConfirmAsync).WithMetadata(new RequestSizeLimitAttribute(MaxFormBytes));
        pages.MapGet(PartyPageRules.ParentPath("{token}/calendar.ics"), GetParentCalendarAsync);
        pages.MapGet(PartyPageRules.InvitePath("{token}"), GetInvitationAsync);
        pages.MapGet(PartyPageRules.InvitePath("{token}/calendar.ics"), GetInvitationCalendarAsync);

        app.MapGet("/manage/parties/parent-page-preview", PreviewAsync)
            .RequireAuthorization(policy => policy.RequireRole("Admin", "Manager"));
    }

    private static async Task<IResult> GetParentPageAsync(string token, string? change, HttpContext context, IPublicPartyPageService service)
    {
        Result<PartyPageView<ParentPartyPage>> result = await service.GetParentPageAsync(token);

        return ParentPage(context, result, token, isChanging: change is not null, answers: null, problem: null);
    }

    private static async Task<IResult> ConfirmAsync(string token, HttpContext context, IPublicPartyPageService service)
    {
        IFormCollection? form = await ReadFormAsync(context);

        if (form is null)
        {
            return Results.StatusCode(StatusCodes.Status400BadRequest);
        }

        ParentAnswers answers = new(
            Number(form["children"]),
            Number(form["adults"]),
            form["allergies"].ToString() switch { "yes" => true, "no" => false, _ => null },
            form["details"].ToString(),
            form["agree"].Count > 0);

        Result<bool> saved = await service.ConfirmAsync(token, answers);

        if (saved.IsSuccess)
        {
            NoStore(context);

            // 303, so going back or refreshing doesn't send the answers again.
            context.Response.Headers[HeaderNames.Location] = PartyPageRules.ParentPath(token);
            return Results.StatusCode(StatusCodes.Status303SeeOther);
        }

        return ParentPage(context, await service.GetParentPageAsync(token), token, isChanging: true, answers, saved.Error);
    }

    private static async Task<IResult> GetInvitationAsync(string token, HttpContext context, IPublicPartyPageService service)
    {
        Result<PartyPageView<PartyInvitation>> result = await service.GetInvitationAsync(token);
        NoStore(context);

        return new RazorComponentResult<InvitationPage>(new Dictionary<string, object?>
        {
            [nameof(InvitationPage.Party)] = result.Data?.Party,
            [nameof(InvitationPage.Venue)] = result.Data?.Venue,
            [nameof(InvitationPage.Token)] = token,
            [nameof(InvitationPage.Failed)] = !result.IsSuccess
        })
        {
            StatusCode = Status(result.IsSuccess, result.Data?.Party is not null)
        };
    }

    private static async Task<IResult> GetParentCalendarAsync(string token, HttpContext context, IPublicPartyPageService service)
    {
        ParentPartyPage? party = (await service.GetParentPageAsync(token)).Data?.Party;

        return party is null ? Results.NotFound() : Calendar(context, party.InviteToken, party.Venue, party.FirstName, party.StartUtc, party.EndUtc, party.StartUtc, null);
    }

    private static async Task<IResult> GetInvitationCalendarAsync(string token, HttpContext context, IPublicPartyPageService service)
    {
        PartyInvitation? party = (await service.GetInvitationAsync(token)).Data?.Party;

        return party is null ? Results.NotFound() : Calendar(context, token, party.Venue, party.FirstName, party.StartUtc, party.EndUtc, party.UpdatedUtc, party.WhatToBring);
    }

    // The page with a made-up party on it, for a manager checking the settings.
    private static async Task<IResult> PreviewAsync(int location, HttpContext context, ICurrentLocationContext currentLocation, IPartyPageService service)
    {
        Result<LocationScope> scope = await currentLocation.GetScopeAsync();

        if (scope.Data is null)
        {
            return Results.Forbid();
        }

        Result<ParentPartyPage> page = await service.GetPreviewAsync(scope.Data, location);
        NoStore(context);

        return page.Data is null ? Results.NotFound() : new RazorComponentResult<ParentPage>(new Dictionary<string, object?>
        {
            [nameof(PartyPages.ParentPage.Party)] = page.Data,
            [nameof(PartyPages.ParentPage.Venue)] = page.Data.Venue,
            [nameof(PartyPages.ParentPage.IsPreview)] = true
        });
    }

    private static RazorComponentResult<ParentPage> ParentPage(HttpContext context, Result<PartyPageView<ParentPartyPage>> result, string token, bool isChanging, ParentAnswers? answers, string? problem)
    {
        NoStore(context);

        return new RazorComponentResult<ParentPage>(new Dictionary<string, object?>
        {
            [nameof(PartyPages.ParentPage.Party)] = result.Data?.Party,
            [nameof(PartyPages.ParentPage.Venue)] = result.Data?.Venue,
            [nameof(PartyPages.ParentPage.Token)] = token,
            [nameof(PartyPages.ParentPage.Failed)] = !result.IsSuccess,
            [nameof(PartyPages.ParentPage.IsChanging)] = isChanging,
            [nameof(PartyPages.ParentPage.Answers)] = answers,
            [nameof(PartyPages.ParentPage.Problem)] = problem
        })
        {
            StatusCode = Status(result.IsSuccess, result.Data?.Party is not null)
        };
    }

    private static IResult Calendar(HttpContext context, string uid, PartyPageVenue venue, string firstName, DateTime startUtc, DateTime endUtc, DateTime updatedUtc, string? description)
    {
        NoStore(context);
        string title = PartyPageText.Title(firstName);
        string calendar = IcsCalendarWriter.Write(title, [new IcsEvent($"{uid}@lanyard", startUtc, endUtc, updatedUtc, title, PartyPageText.Place(venue), description, null)]);

        return Results.File(Encoding.UTF8.GetBytes(calendar), "text/calendar; charset=utf-8", "party.ics");
    }

    private static int Status(bool loaded, bool isOpen) =>
        !loaded ? StatusCodes.Status503ServiceUnavailable : isOpen ? StatusCodes.Status200OK : StatusCodes.Status404NotFound;

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static int Number(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : -1;

    private static async Task<IFormCollection?> ReadFormAsync(HttpContext context)
    {
        if (!context.Request.HasFormContentType)
        {
            return null;
        }

        try
        {
            return await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (Exception ex) when (ex is BadHttpRequestException or InvalidDataException)
        {
            return null;
        }
    }
}
