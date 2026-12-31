using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lanyard.Application.Services.Common;

public sealed record MistypedSetting(string Name, string Used);

// Reads settings that must never stop the app. The usual binding throws on a value it can't read; this
// uses something safe instead and notes the setting's name, for whoever uses it to log.
public sealed class ForgivingSettings(IConfigurationSection section)
{
    private readonly List<MistypedSetting> _mistyped = [];

    // Full names, such as "ErrorAlerts:Errors". Never the values: one could be a secret in the wrong place.
    public IReadOnlyList<MistypedSetting> Mistyped => _mistyped;

    public int Number(string name, int otherwise) =>
        Read<int>(name, otherwise, otherwise, text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : null);

    public bool YesNo(string name, bool otherwise, bool? whenMistyped = null) =>
        Read<bool>(name, otherwise, whenMistyped ?? otherwise, text => bool.TryParse(text, out bool yes) ? yes : null);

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
