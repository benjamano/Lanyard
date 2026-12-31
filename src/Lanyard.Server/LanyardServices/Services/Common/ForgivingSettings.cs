using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Common;

public sealed record MistypedSetting(string Name, string Used);

public static class MistypedSettingLogging
{
    public static void LogMistyped(this ILogger logger, IReadOnlyList<MistypedSetting> settings)
    {
        foreach (MistypedSetting setting in settings)
        {
            logger.LogWarning("The setting {Setting} can't be read, so {Used} is used instead", setting.Name, setting.Used);
        }
    }
}

// Reads settings that must never stop the app. The usual binding throws on a value it can't read; this
// uses something safe instead and notes the setting's name, for whoever uses it to log.
public sealed class ForgivingSettings(IConfigurationSection section)
{
    private readonly List<MistypedSetting> _mistyped = [];

    // Full names, such as "ErrorAlerts:Errors". Never the values: one could be a secret in the wrong place.
    public IReadOnlyList<MistypedSetting> Mistyped => _mistyped;

    public int Number(string name, int otherwise, int? whenMistyped = null) =>
        Read<int>(name, otherwise, whenMistyped ?? otherwise, text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : null);

    // "NaN" and "Infinity" count as typos: a limit set to one would always or never be reached.
    public double Decimal(string name, double otherwise) =>
        Read<double>(name, otherwise, otherwise, text => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : null);

    public bool YesNo(string name, bool otherwise, bool? whenMistyped = null) =>
        Read<bool>(name, otherwise, whenMistyped ?? otherwise, text => bool.TryParse(text, out bool yes) ? yes : null);

    public TimeOnly Time(string name, TimeOnly otherwise) =>
        Read<TimeOnly>(name, otherwise, otherwise, text => TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out TimeOnly time) ? time : null);

    private T Read<T>(string name, T otherwise, T whenMistyped, Func<string, T?> parse) where T : struct
    {
        if (section[name] is not string text || string.IsNullOrWhiteSpace(text))
        {
            return otherwise;
        }

        if (parse(text) is T value)
        {
            return value;
        }

        _mistyped.Add(new MistypedSetting($"{section.Path}:{name}", FormattableString.Invariant($"{whenMistyped}")));

        return whenMistyped;
    }
}
