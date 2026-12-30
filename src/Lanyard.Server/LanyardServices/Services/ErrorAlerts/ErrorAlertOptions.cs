namespace Lanyard.Application.Services.ErrorAlerts;

/// <summary>When Platform Admins are told that errors have jumped, bound from "ErrorAlerts".</summary>
public class ErrorAlertOptions
{
    public const string SectionName = "ErrorAlerts";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How many errors within the window set off an alert. One failure is often logged two or three
    /// times on its way up, and each counts.
    /// </summary>
    public int Errors { get; set; } = 20;

    public int WindowMinutes { get; set; } = 5;

    /// <summary>How long after an alert before there can be another.</summary>
    public int QuietMinutes { get; set; } = 30;

    // Never more than the tally holds, or the alert could never go off.
    public int Threshold => Math.Clamp(Errors, 1, ErrorTally.Most);

    public TimeSpan Window => TimeSpan.FromMinutes(Math.Max(1, WindowMinutes));

    public TimeSpan Quiet => TimeSpan.FromMinutes(Math.Max(1, QuietMinutes));
}
