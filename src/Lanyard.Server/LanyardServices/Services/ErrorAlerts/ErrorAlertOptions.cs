using Lanyard.Application.Services.Common;
using Microsoft.Extensions.Configuration;

namespace Lanyard.Application.Services.ErrorAlerts;

/// <summary>When Platform Admins are told that errors have jumped, bound from "ErrorAlerts".</summary>
public class ErrorAlertOptions
{
    public const string SectionName = "ErrorAlerts";

    // A week. Far bigger numbers would overflow the clock.
    private const int MostMinutes = 7 * 24 * 60;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How many errors within the window set off an alert. One failure is often logged two or three
    /// times on its way up, and each counts.
    /// </summary>
    public int Errors { get; set; } = 20;

    public int WindowMinutes { get; set; } = 5;

    /// <summary>How long after an alert before there can be another.</summary>
    public int QuietMinutes { get; set; } = 30;

    /// <summary>Settings that couldn't be read, and what is used instead. Logged at start-up.</summary>
    public IReadOnlyList<MistypedSetting> Mistyped { get; private set; } = [];

    public void Read(IConfigurationSection section)
    {
        ForgivingSettings settings = new(section);
        Enabled = settings.YesNo(nameof(Enabled), Enabled);
        Errors = settings.Number(nameof(Errors), Errors);
        WindowMinutes = settings.Number(nameof(WindowMinutes), WindowMinutes);
        QuietMinutes = settings.Number(nameof(QuietMinutes), QuietMinutes);
        Mistyped = settings.Mistyped;
    }

    // Never more than the tally holds, or the alert could never go off.
    public int Threshold => Math.Clamp(Errors, 1, ErrorTally.Most);

    public TimeSpan Window => TimeSpan.FromMinutes(Math.Clamp(WindowMinutes, 1, MostMinutes));

    public TimeSpan Quiet => TimeSpan.FromMinutes(Math.Clamp(QuietMinutes, 1, MostMinutes));
}
