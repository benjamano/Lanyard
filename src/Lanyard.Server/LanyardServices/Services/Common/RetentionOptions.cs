using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Common;

/// <summary>How long a clear-out keeps things.</summary>
/// <param name="days">What is used when nothing, or a blank, is set.</param>
/// <param name="purgeAfterTypo">
/// For records about people, which must not be kept forever: a value that can't be read uses
/// <paramref name="days"/>. For the rest it deletes nothing, as the default could be shorter than
/// whoever set it meant, and a purge can't be undone.
/// </param>
public abstract class RetentionOptions(int days, bool purgeAfterTypo = false)
{
    // A century. Much more, and the date to delete from would be before the calendar starts.
    private const int MostDays = 36_500;

    /// <summary>Zero or negative disables the purge.</summary>
    public int RetentionDays { get; set; } = days;

    private IReadOnlyList<MistypedSetting> _mistyped = [];

    public void Read(IConfigurationSection section)
    {
        ForgivingSettings settings = new(section);
        RetentionDays = Math.Min(settings.Number(nameof(RetentionDays), RetentionDays, whenMistyped: purgeAfterTypo ? RetentionDays : 0), MostDays);
        _mistyped = settings.Mistyped;
    }

    /// <summary>
    /// Whether to delete nothing. Asked at every purge, so that a setting that can't be read is logged
    /// each time and can't go unnoticed for months.
    /// </summary>
    public bool KeepsEverything(ILogger logger)
    {
        if (purgeAfterTypo)
        {
            logger.LogMistyped(_mistyped);
        }
        else
        {
            foreach (MistypedSetting setting in _mistyped)
            {
                logger.LogWarning("The setting {Setting} can't be read, so old records weren't deleted", setting.Name);
            }
        }

        return RetentionDays <= 0;
    }
}
