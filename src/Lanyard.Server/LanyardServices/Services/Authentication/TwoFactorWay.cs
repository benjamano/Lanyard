using Microsoft.AspNetCore.Identity;

namespace Lanyard.Application.Services.Authentication;

// The kinds of code the two-factor page takes. The kind that was tried travels in the page's address
// (?way=) after a failure, so the page comes back ready for the same one.
public static class TwoFactorWay
{
    public const string QueryName = "way";

    // Not one of Identity's token providers: recovery codes are redeemed on their own.
    public const string RecoveryCode = "RecoveryCode";

    // The value if it's one of the three, else null. It comes from a form or an address, so nothing
    // else is ever passed on or shown.
    public static string? Known(string? way) => way switch
    {
        RecoveryCode => RecoveryCode,
        _ when way == TokenOptions.DefaultAuthenticatorProvider => TokenOptions.DefaultAuthenticatorProvider,
        _ when way == TokenOptions.DefaultEmailProvider => TokenOptions.DefaultEmailProvider,
        _ => null
    };
}
