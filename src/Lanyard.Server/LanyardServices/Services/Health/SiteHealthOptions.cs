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
}
