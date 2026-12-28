using System.Text;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame.Pipeline;

namespace Lanyard.Shared.LaserGame;

/// <param name="Recognised">False when Lanyard ignores a packet like this because it can't make sense of it.</param>
/// <param name="Kind">What it is, in a word or two.</param>
/// <param name="Fields">What was read from it, or the bare fields when it isn't recognised.</param>
public sealed record LaserPacketDescription(bool Recognised, string Kind, IReadOnlyList<KeyValuePair<string, string>> Fields);

/// <summary>
/// Says what a control box packet means, by the same rules <see cref="LaserGameActions"/> plays a game
/// by. For reading a recording back; it changes nothing.
/// </summary>
public static class LaserPacketDescriber
{
    public static LaserPacketDescription Describe(ReadOnlySpan<byte> payload)
    {
        string[] fields = LaserPacketDecoder.Decode(payload);

        if (fields.Length == 0 || !int.TryParse(fields[0], out int type) || fields.Length < LaserPacketDecoder.MinimumFieldCount(type))
        {
            return Unrecognised(fields);
        }

        return type switch
        {
            LaserPacketDecoder.TimingPacket => Timing(fields),
            LaserPacketDecoder.TeamScorePacket => new(true, "Team score", Bare(fields, from: 1)),
            LaserPacketDecoder.PlayerScorePacket => PlayerScore(fields),
            LaserPacketDecoder.GameStatusPacket => Status(fields),
            LaserPacketDecoder.ShotConfirmedPacket => Shot(fields),
            _ => Unrecognised(fields),
        };
    }

    /// <summary>The payload as text, with anything that can't be printed as a dot.</summary>
    public static string Text(ReadOnlySpan<byte> payload) =>
        string.Create(payload.Length, payload, static (text, bytes) =>
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                text[i] = bytes[i] is >= 0x20 and < 0x7F ? (char)bytes[i] : '.';
            }
        });

    private static LaserPacketDescription Timing(string[] fields)
    {
        if (!int.TryParse(fields[3], out int secondsLeft))
        {
            return Unrecognised(fields);
        }

        return new(true, "Time left",
        [
            new("game", Clean(fields[1])),
            new("mode", LaserGameModes.TryParse(fields[2], out GameMode mode) ? mode.ToString() : $"unknown ({Clean(fields[2])})"),
            new("secondsLeft", secondsLeft.ToString()),
        ]);
    }

    private static LaserPacketDescription PlayerScore(string[] fields)
    {
        if (!int.TryParse(fields[1], out int gun) || !int.TryParse(fields[2], out int team) || !int.TryParse(fields[3], out int score) || !int.TryParse(fields[7], out int accuracy))
        {
            return Unrecognised(fields);
        }

        return new(true, "Player score",
        [
            new("gun", gun.ToString()),
            new("team", team switch { 0 => "red", 2 => "green", _ => $"{team}" }),
            new("score", score.ToString()),
            new("rank", Clean(fields[4])),
            new("shotsFired", Clean(fields[6])),
            new("accuracy", accuracy.ToString()),
        ]);
    }

    private static LaserPacketDescription Status(string[] fields)
    {
        // The box sends one with nothing in it every few seconds.
        if (string.IsNullOrWhiteSpace(fields[1]))
        {
            return new(true, "Game status", [new("status", "Blank")]);
        }

        string[] parts = fields[1].Split('@');

        if (LaserGameActions.LooksLikeSettings(parts))
        {
            return new(true, "Game settings", [new("settings", Clean(fields[1]))]);
        }

        return int.TryParse(fields[1].Replace("@", ""), out int status) && System.Enum.IsDefined((GameStatus)status)
            ? new(true, "Game status", [new("status", ((GameStatus)status).ToString())])
            : Unrecognised(fields);
    }

    private static LaserPacketDescription Shot(string[] fields) =>
        int.TryParse(fields[1], out int hit) && int.TryParse(fields[2], out int by)
            ? new(true, "Hit", [new("gunHit", hit.ToString()), new("shotByGun", by.ToString())])
            : Unrecognised(fields);

    private static LaserPacketDescription Unrecognised(string[] fields) => new(false, "Not recognised", Bare(fields, from: 0));

    private static List<KeyValuePair<string, string>> Bare(string[] fields, int from) =>
        [.. fields.Skip(from).Select((x, i) => new KeyValuePair<string, string>($"field{i + from}", Clean(x)))];

    private static string Clean(string field) => Text(Encoding.Latin1.GetBytes(field));
}
