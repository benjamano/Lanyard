using Lanyard.Application.Services.Common;
using Microsoft.Extensions.Configuration;

namespace Lanyard.Application.Services.Demo;

// "Demo" section of configuration (Demo__Enabled etc. in the environment).
public class DemoOptions
{
    public const string SectionName = "Demo";

    // Turns on everything demo-related: seeding the demo company, the homepage's one-click logins
    // and the nightly reset. Off by default, so nothing about the demo exists until it's set.
    public bool Enabled { get; set; }

    // When the demo company is wiped and reseeded each day, in UK time.
    public TimeOnly ResetTimeUk { get; set; } = new(4, 0);

    /// <summary>Settings that couldn't be read, and what is used instead. Logged at start-up.</summary>
    public IReadOnlyList<MistypedSetting> Mistyped { get; private set; } = [];

    public void Read(IConfigurationSection section)
    {
        ForgivingSettings settings = new(section);
        Enabled = settings.YesNo(nameof(Enabled), Enabled, whenMistyped: false);
        ResetTimeUk = settings.Time(nameof(ResetTimeUk), ResetTimeUk);
        Mistyped = settings.Mistyped;
    }
}
