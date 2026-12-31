using Lanyard.Application.Services.Common;
using Microsoft.Extensions.Configuration;

namespace Lanyard.Application.Services.Health;

/// <summary>What /health checks, bound from "Health".</summary>
public class SiteHealthOptions
{
    public const string SectionName = "Health";

    /// <summary>
    /// Whether the database must hold a company that somebody works at, so an app pointed at an empty
    /// or wrong database counts as down. Off by default, as a new install has nobody in it yet.
    /// </summary>
    public bool RequireRealCompany { get; set; }

    /// <summary>Settings that couldn't be read, and what is used instead. Logged at the first check.</summary>
    public IReadOnlyList<MistypedSetting> Mistyped { get; private set; } = [];

    public void Read(IConfigurationSection section)
    {
        ForgivingSettings settings = new(section);
        // Whoever typed something here wanted the check, and a working site passes it either way.
        RequireRealCompany = settings.YesNo(nameof(RequireRealCompany), RequireRealCompany, whenMistyped: true);
        Mistyped = settings.Mistyped;
    }
}
