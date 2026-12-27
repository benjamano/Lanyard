using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.DTO.Clients;

public sealed record KioskScreenSignIn(int DisplayIndex, KioskSignInMode Mode);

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

    public bool Any => On.Any();

    public KioskSignInMode ModeOf(int displayIndex) => Screens.FirstOrDefault(x => x.DisplayIndex == displayIndex)?.Mode ?? KioskSignInMode.Off;

    public KioskScreenSignIns With(int displayIndex, KioskSignInMode mode) =>
        new() { Screens = [.. Screens.Where(x => x.DisplayIndex != displayIndex).Append(new(displayIndex, mode)).OrderBy(x => x.DisplayIndex)] };

    /// <summary>What was read again, keeping the screens changed here since <paramref name="saved"/>.</summary>
    public KioskScreenSignIns Over(KioskScreenSignIns saved, KioskScreenSignIns read) =>
        Screens.Where(x => x.Mode != saved.ModeOf(x.DisplayIndex)).Aggregate(read, (result, x) => result.With(x.DisplayIndex, x.Mode));

    public bool Equals(KioskScreenSignIns? other) => other is not null && On.SequenceEqual(other.On);

    public override int GetHashCode()
    {
        HashCode hash = new();

        foreach (KioskScreenSignIn screen in On)
        {
            hash.Add(screen);
        }

        return hash.ToHashCode();
    }
}
