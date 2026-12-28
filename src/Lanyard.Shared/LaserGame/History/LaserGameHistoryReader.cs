using System.Text;
using Lanyard.Shared.DTO;
using Lanyard.Shared.LaserGame.Capture;

namespace Lanyard.Shared.LaserGame.History;

/// <summary>Reads back the games <see cref="LaserGameRecorder"/> keeps. Reads files, so call it on a background thread.</summary>
public static class LaserGameHistoryReader
{
    public const int DefaultGames = 50;
    public const int MaxGames = 200;
    public const int DefaultPackets = 200;
    public const int MaxPackets = 500;

    /// <summary>The reply is one hub message, and the hub refuses any over 256 KB.</summary>
    public const int MaxBytes = 150 * 1024;

    // A packet's own JSON around its payload, generously.
    private const int PerPacketOverheadBytes = 90;

    // Longer than any footer.
    private const int TailBytes = 1024;

    /// <param name="keepGoing">Asked before each game after the first; false gives what's been found so far.</param>
    public static LaserGameListDTO List(string directory, LaserGameSearchDTO search, Func<bool>? keepGoing = null)
    {
        int max = search.MaxGames <= 0 ? DefaultGames : Math.Min(search.MaxGames, MaxGames);
        List<(DateTime StartedUtc, string Path)> files = LaserGameFiles.List(directory);
        LaserGameListDTO list = new() { KeptSinceUtc = files.Count == 0 ? null : files[0].StartedUtc };

        foreach ((DateTime startedUtc, string path) in Enumerable.Reverse(files))
        {
            if (startedUtc < search.FromUtc || startedUtc > search.ToUtc)
            {
                continue;
            }

            if (list.Games.Count == max || (list.Games.Count > 0 && keepGoing?.Invoke() == false))
            {
                list.More = true;
                break;
            }

            list.Games.Add(Summarise(startedUtc, path));
        }

        return list;
    }

    /// <summary>Null when the kiosk has no such game.</summary>
    public static async Task<LaserPacketPageDTO?> ReadPacketsAsync(string directory, LaserPacketSearchDTO search, CancellationToken cancellationToken)
    {
        if (!LaserGameFiles.TryParseId(search.GameId, out DateTime startedUtc) || !File.Exists(LaserGameFiles.PathFor(directory, startedUtc)))
        {
            return null;
        }

        await using FileStream file = Open(LaserGameFiles.PathFor(directory, startedUtc));
        LaserCapture capture = await LaserCaptureReader.ReadAsync(file, cancellationToken);

        int max = search.MaxPackets <= 0 ? DefaultPackets : Math.Min(search.MaxPackets, MaxPackets);
        long startedMs = (long)(startedUtc - capture.Header.RecordedAtUtc).TotalMilliseconds;
        LaserPacketPageDTO page = new() { StartedUtc = startedUtc };
        int usedBytes = 0;

        for (int i = Math.Max(0, search.After); i < capture.Packets.Count; i++)
        {
            LaserCapturePacket packet = capture.Packets[i];
            long offsetMs = packet.OffsetMs - startedMs;

            if (offsetMs < search.FromSeconds * 1000 || offsetMs > search.ToSeconds * 1000
                || (search.UnrecognisedOnly && LaserPacketDescriber.Describe(packet.Payload).Recognised))
            {
                continue;
            }

            // Base64 takes four bytes for three.
            int bytes = PerPacketOverheadBytes + (packet.Payload.Length * 4 / 3);

            if (page.Packets.Count == max || (page.Packets.Count > 0 && usedBytes + bytes > MaxBytes))
            {
                page.After = page.Packets[^1].Number;
                break;
            }

            usedBytes += bytes;
            page.Packets.Add(new RecordedLaserPacketDTO { Number = i + 1, OffsetMs = offsetMs, Payload = packet.Payload, Masked = packet.Masked });
        }

        return page;
    }

    private static RecordedLaserGameDTO Summarise(DateTime startedUtc, string path)
    {
        RecordedLaserGameDTO game = new() { Id = LaserGameFiles.IdFor(startedUtc), StartedUtc = startedUtc };

        try
        {
            using FileStream file = Open(path);
            string? header = new StreamReader(file, Encoding.UTF8).ReadLine();

            byte[] tail = new byte[Math.Min(TailBytes, file.Length)];
            file.Seek(-tail.Length, SeekOrigin.End);
            file.ReadExactly(tail);
            string last = Encoding.UTF8.GetString(tail).TrimEnd('\n').Split('\n')[^1];

            // Just those two lines are a whole, if empty, recording when the game was finished off properly.
            if (last.StartsWith("{\"end\"", StringComparison.Ordinal) && LaserCaptureReader.Parse($"{header}\n{last}\n") is { Footer: LaserCaptureFooter footer } capture)
            {
                game.Packets = footer.Packets;
                game.Unrecognised = footer.Unrecognised;
                game.Dropped = footer.Dropped;
                game.EndedUtc = footer.GameEndedMs is long endedMs ? capture.Header.RecordedAtUtc.AddMilliseconds(endedMs) : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LaserCaptureFormatException)
        {
            // Still worth saying there was a game.
        }

        return game;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
