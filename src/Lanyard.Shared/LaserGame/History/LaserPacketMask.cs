namespace Lanyard.Shared.LaserGame.History;

/// <summary>
/// Hides letters in a packet before it's kept. The packets Lanyard understands hold only numbers, but
/// nobody knows what's in the rest, and a control box can hold players' names.
/// </summary>
public static class LaserPacketMask
{
    private const byte Hidden = (byte)'x';

    /// <summary>Letters, and every byte outside ASCII, become "x". The length stays the same. False when there were none.</summary>
    public static bool Apply(Span<byte> payload)
    {
        bool masked = false;

        foreach (ref byte value in payload)
        {
            if (value >= 0x80 || char.IsAsciiLetter((char)value))
            {
                value = Hidden;
                masked = true;
            }
        }

        return masked;
    }
}
