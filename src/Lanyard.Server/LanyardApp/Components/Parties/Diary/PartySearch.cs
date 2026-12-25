using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Parties.Diary;

public static class PartySearch
{
    // Any part of the child's or parent's name, or of the phone number however it was spaced.
    public static bool Matches(PartyBooking party, string search)
    {
        string wanted = search.Trim();

        if (party.ChildName.Contains(wanted, StringComparison.OrdinalIgnoreCase)
            || party.ContactName.Contains(wanted, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string digits = Digits(wanted);

        // Letters as well as numbers is a name, not a phone number.
        return digits.Length > 0 && !wanted.Any(char.IsLetter) && Digits(party.ContactPhone).Contains(digits, StringComparison.Ordinal);
    }

    // +44 7700 900123 and 07700 900123 are the same phone.
    private static string Digits(string value)
    {
        string digits = new([.. value.Where(char.IsAsciiDigit)]);

        return digits.StartsWith("44", StringComparison.Ordinal) && value.TrimStart().StartsWith('+') ? $"0{digits[2..]}" : digits;
    }
}
