using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Common;

/// <summary>How long a clear-out keeps things.</summary>
public abstract class RetentionOptions(int days)
{
    /// <summary>Zero or negative disables the purge.</summary>
    public int RetentionDays { get; set; } = days;

    private string? _mistyped;

    public void Read(IConfigurationSection section)
    {
        // Not the default: that could be shorter than whoever set this meant, and a purge can't be undone.
        ForgivingSettings settings = new(section);
        RetentionDays = settings.Number(nameof(RetentionDays), RetentionDays, whenMistyped: 0);
        _mistyped = settings.Mistyped.FirstOrDefault()?.Name;
    }

    /// <summary>
    /// Whether to delete nothing. Asked at every purge, so that a setting that can't be read is logged
    /// each time one is skipped and can't go unnoticed for months.
    /// </summary>
    public bool KeepsEverything(ILogger logger)
    {
        if (_mistyped is not null)
        {
            logger.LogWarning("The setting {Setting} can't be read, so old records weren't deleted", _mistyped);
        }

        return RetentionDays <= 0;
    }
}
