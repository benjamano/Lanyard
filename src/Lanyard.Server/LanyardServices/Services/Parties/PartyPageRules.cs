using System.Security.Cryptography;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.WebUtilities;

namespace Lanyard.Application.Services.Parties;

/// <summary>When a party's links stop, when a parent can still change their answers, and how their allergies join staff's.</summary>
public static class PartyPageRules
{
    public const int MaxDaysBefore = 14;
    public const int MaxGuests = 300;
    public const int MaxAllergyLength = 500;

    // How long allergy notes are kept after a party. The privacy policy and the parent page both say
    // 30 days, so change them together.
    public const int AllergyRetentionDays = 30;

    private static readonly TimeOnly ChangesCloseAt = new(18, 0);

    // 128 random bits, as 22 characters: short enough for a text message.
    private const int TokenBytes = 16;
    private const int TokenLength = 22;

    public static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(TokenBytes));

    public static bool IsToken(string token) => token.Length == TokenLength;

    public static string ParentPath(string token) => $"/p/{token}";

    public static string InvitePath(string token) => $"/i/{token}";

    public static DateTime ChangesCloseUtc(DateTime startUtc, int daysBefore) =>
        daysBefore <= 0 ? startUtc : RotaTime.ToUtc(RotaTime.LocalDate(startUtc).AddDays(-daysBefore), ChangesCloseAt);

    /// <summary>Both links stop at the end of the day the party finishes on.</summary>
    public static DateTime LinksEndUtc(DateTime endUtc) => RotaTime.StartOfDayUtc(RotaTime.LocalDate(endUtc).AddDays(1));

    /// <summary>
    /// Swaps the parent's part of a booking's allergy notes for a new one, leaving what staff typed.
    /// When staff have edited the parent's part it stays as they left it, and the new text is added:
    /// an allergy listed twice does less harm than one lost.
    /// </summary>
    public static string? ReplaceParentAllergies(string? notes, string? previous, string? next)
    {
        const string separator = "; ";
        string rest = notes?.Trim() ?? string.Empty;

        if (!string.IsNullOrEmpty(previous))
        {
            // Between separators, so it's found wherever staff have added something, and never inside a longer note.
            string all = separator + rest + separator;
            int at = all.LastIndexOf(separator + previous + separator, StringComparison.Ordinal);

            if (at >= 0)
            {
                string before = all[..at], after = all[(at + separator.Length + previous.Length + separator.Length)..];
                rest = string.Join(separator, new[] { before.Length == 0 ? before : before[separator.Length..], after.Length == 0 ? after : after[..^separator.Length] }.Where(x => x.Length > 0));
            }
        }

        string joined = string.Join(separator, new[] { rest, next }.Where(x => !string.IsNullOrWhiteSpace(x)));

        return joined.Length == 0 ? null : joined;
    }

    /// <summary>One line, so it reads the same on the board and on a printed food sheet.</summary>
    public static string? CleanAllergies(string? text)
    {
        string[] lines = (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return lines.Length == 0 ? null : string.Join(", ", lines);
    }

    public static string? Check(ParentAnswers answers, bool alreadyGiven) =>
        answers.Children is < 1 or > MaxGuests ? "Enter how many children are coming."
        : answers.Adults is < 0 or > MaxGuests ? "Enter how many adults are coming."
        : answers.HasAllergies is not bool has ? "Choose Yes or No for allergies and food needs."
        : !has ? null
        : CleanAllergies(answers.Allergies) is not string text ? alreadyGiven ? null : "Tell us what we need to know."
        : text.Length > MaxAllergyLength ? $"Keep it under {MaxAllergyLength} characters."
        : !answers.AgreesToUse ? "Tick the box so we can use this."
        : null;
}
