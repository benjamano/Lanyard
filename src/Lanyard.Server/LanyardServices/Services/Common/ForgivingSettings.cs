using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lanyard.Application.Services.Common;

// Reads settings that must never stop the app. The usual binding throws on a value it can't read; this
// keeps the default and notes the setting's name, for whoever uses it to log.
public sealed class ForgivingSettings(IConfigurationSection section)
{
    private readonly List<string> _mistyped = [];

    // Full names, such as "ErrorAlerts:Errors". Never the values: one could be a secret in the wrong place.
    public IReadOnlyList<string> Mistyped => _mistyped;

    public int Number(string name, int otherwise) =>
        Read<int>(name, otherwise, text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : null);

    public bool YesNo(string name, bool otherwise) =>
        Read<bool>(name, otherwise, text => bool.TryParse(text, out bool yes) ? yes : null);

    private T Read<T>(string name, T otherwise, Func<string, T?> parse) where T : struct
    {
        if (section[name] is not string text || string.IsNullOrWhiteSpace(text))
        {
            return otherwise;
        }

        if (parse(text) is T value)
        {
            return value;
        }

        _mistyped.Add($"{section.Path}:{name}");

        return otherwise;
    }
}
