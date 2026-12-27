namespace Lanyard.Infrastructure.Models;

/// <summary>
/// One thing somebody did on a kiosk screen staff sign in on. Purged with the sign-ins, after
/// KioskSignInOptions.RetentionDays.
/// </summary>
public class KioskActivity : ICompanyOwned
{
    public const int WhatMaxLength = 200;

    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public int DisplayIndex { get; set; }

    // Whose sign-in it was done in. Null means nobody was signed in: a widget anybody may use. Goes
    // with the sign-in, so erasing a person never leaves what they did looking like nobody's.
    public Guid? KioskSignInId { get; set; }
    public KioskSignIn? KioskSignIn { get; set; }

    // As it is read after their name: "Paused the music". Never what they typed.
    public required string What { get; set; }

    public DateTime AtUtc { get; set; }
}
