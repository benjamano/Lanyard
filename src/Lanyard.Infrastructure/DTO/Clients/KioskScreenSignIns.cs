using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.DTO.Clients;

/// <param name="HasInput">Whether the screen has a touchscreen or mouse. Without one, only a phone can sign in there.</param>
public sealed record KioskScreenSignIn(int DisplayIndex, KioskSignInMode Mode, bool HasInput = true);

/// <summary>
/// What each of a kiosk's screens shows before sign-in, on its settings page. Equal when every screen
/// is set the same, like the other boxes there.
/// </summary>
public sealed record KioskScreenSignIns
{
    public static readonly KioskScreenSignIns None = new();

    /// <summary>In screen order. A screen that isn't here has no sign-in.</summary>
    public IReadOnlyList<KioskScreenSignIn> Screens { get; init; } = [];

    private IEnumerable<KioskScreenSignIn> On => Screens.Where(x => x.Mode != KioskSignInMode.Off);

    // The rest are as a screen that isn't listed.
    private IEnumerable<KioskScreenSignIn> Set => Screens.Where(x => x != new KioskScreenSignIn(x.DisplayIndex, KioskSignInMode.Off));

    public bool Any => On.Any();

    /// <summary>Whether any screen with sign-in can only be signed in on with a phone.</summary>
    public bool NeedsQr => On.Any(x => !x.HasInput);

    public KioskScreenSignIn Of(int displayIndex) => Screens.FirstOrDefault(x => x.DisplayIndex == displayIndex) ?? new(displayIndex, KioskSignInMode.Off);

    public KioskSignInMode ModeOf(int displayIndex) => Of(displayIndex).Mode;

    public KioskScreenSignIns With(int displayIndex, KioskSignInMode mode) => With(Of(displayIndex) with { Mode = mode });

    public KioskScreenSignIns With(KioskScreenSignIn screen) =>
        new() { Screens = [.. Screens.Where(x => x.DisplayIndex != screen.DisplayIndex).Append(screen).OrderBy(x => x.DisplayIndex)] };

    /// <summary>The screens that differ from <paramref name="saved"/>.</summary>
    public IReadOnlyList<KioskScreenSignIn> ChangedSince(KioskScreenSignIns saved) => [.. Screens.Where(x => x != saved.Of(x.DisplayIndex))];

    /// <summary>What was read again, keeping the screens changed here since <paramref name="saved"/>.</summary>
    public KioskScreenSignIns Over(KioskScreenSignIns saved, KioskScreenSignIns read) =>
        ChangedSince(saved).Aggregate(read, (result, x) => result.With(x));

    public bool Equals(KioskScreenSignIns? other) => other is not null && Set.SequenceEqual(other.Set);

    public override int GetHashCode()
    {
        HashCode hash = new();

        foreach (KioskScreenSignIn screen in Set)
        {
            hash.Add(screen);
        }

        return hash.ToHashCode();
    }
}
