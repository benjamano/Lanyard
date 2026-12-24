namespace Lanyard.Application.Services;

/// <summary>
/// What to call a gun wherever one is shown or spoken: its name when it has one, "Gun 7" when it
/// doesn't. Everything that labels a gun goes through here, so the same gun is never "Gun 4" in
/// one place and a name in another.
/// </summary>
public static class GunLabel
{
    /// <summary>The gun's name, or "Gun 7" when it has none.</summary>
    public static string For(int gunId, string? name) => NameOrNull(name) ?? $"Gun {gunId}";

    /// <summary>The trimmed name, or null when there isn't one.</summary>
    public static string? NameOrNull(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();
}
