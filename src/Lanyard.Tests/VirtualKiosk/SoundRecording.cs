using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// A stretch of a recording: one test song's tone, or silence (Tone is null).
internal sealed record SoundStretch(int? Tone, TimeSpan Start, TimeSpan End)
{
    public TimeSpan Length => End - Start;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{(Tone is int tone ? $"{tone} Hz" : "silence")} {Start.TotalSeconds:0.00}-{End.TotalSeconds:0.00} s");
}

// What came out of the sound card while the kiosk was playing. Each test song is one steady tone, so
// the recording says which song was playing when, and any moment it wasn't.
internal sealed class SoundRecording
{
    // Short enough to hear one missed buffer (the kiosk's are 60 ms) for what it is.
    private static readonly TimeSpan SliceLength = TimeSpan.FromMilliseconds(10);

    // Long enough to tell the tones apart, and a whole number of cycles of each (see TestSongs).
    private static readonly TimeSpan ToneWindow = TimeSpan.FromMilliseconds(50);

    // A slice this much quieter than the music counts as silent.
    private const double SilentShareOfMusic = 0.1;

    // Quieter than this and there was no music to compare with: about -66 dB.
    private const double NoMusicLoudness = 0.0005;

    private readonly float[] _samples;
    private readonly int _sampleRate;
    private readonly double[] _loudness;
    private readonly double _silentBelow;

    public SoundRecording(float[] samples, int sampleRate, TimeSpan lost = default)
    {
        Lost = lost;
        _samples = samples;
        _sampleRate = sampleRate;

        int perSlice = SamplesIn(SliceLength);
        _loudness = new double[samples.Length / perSlice];

        for (int slice = 0; slice < _loudness.Length; slice++)
        {
            double sum = 0;

            for (int i = slice * perSlice; i < (slice + 1) * perSlice; i++)
            {
                sum += (double)samples[i] * samples[i];
            }

            _loudness[slice] = Math.Sqrt(sum / perSlice);
        }

        double[] audible = [.. _loudness.Where(x => x > NoMusicLoudness).Order()];
        double typical = audible.Length == 0 ? 0 : audible[audible.Length / 2];
        _silentBelow = Math.Max(NoMusicLoudness, typical * SilentShareOfMusic);
    }

    /// <summary>How much Windows threw away because the recorder didn't keep up.</summary>
    public TimeSpan Lost { get; }

    public TimeSpan Length => TimeSpan.FromSeconds((double)_samples.Length / _sampleRate);

    // The recording as songs and silences, in order. Anything much quieter than the music for a slice
    // or more is its own stretch, so a skip in the middle of a song splits the song in two.
    public IReadOnlyList<SoundStretch> Stretches(params int[] tones)
    {
        List<SoundStretch> stretches = [];

        foreach ((int start, int end, bool silent) in Runs())
        {
            if (silent)
            {
                stretches.Add(new SoundStretch(null, start * SliceLength, end * SliceLength));
            }
            else
            {
                AddTones(stretches, start, end, tones);
            }
        }

        return stretches;
    }

    // The same in words, from the first sound on. It can end on a silence, which matters as much as
    // one in the middle: that's music that stopped and never came back.
    public string Describe(params int[] tones)
    {
        IReadOnlyList<SoundStretch> heard = FromTheFirstSound(tones);
        return heard.Count == 0 ? "nothing at all" : string.Join(", ", heard);
    }

    // Fails unless these songs were heard in this order, each right through in one piece with next to
    // nothing between them, and the last one still playing when the recording stopped.
    public void AssertPlayedThrough(TimeSpan songLength, params int[] tones)
    {
        int[] different = [.. tones.Distinct()];
        IReadOnlyList<SoundStretch> heard = FromTheFirstSound(different);
        IReadOnlyList<SoundStretch> songs = [.. heard.Where(x => x.Tone is not null)];
        string butHeard = $"but this was heard: {Describe(different)}";

        CollectionAssert.AreEqual(tones, songs.Select(x => x.Tone!.Value).ToArray(), $"The music should have been {string.Join(", then ", tones.Select(x => $"{x} Hz"))}, {butHeard}");

        foreach (SoundStretch song in songs.SkipLast(1))
        {
            Assert.AreEqual(songLength.TotalSeconds, song.Length.TotalSeconds, 0.25, $"Each song should have played right through, {butHeard}");
        }

        double longestSilence = heard.Where(x => x.Tone is null).Select(x => x.Length.TotalSeconds).DefaultIfEmpty(0).Max();
        Assert.IsLessThan(1, longestSilence, $"The music should never have stopped for as long as a second, {butHeard}");
        Assert.IsGreaterThan(3, songs[^1].Length.TotalSeconds, $"The last song should have kept playing, {butHeard}");
    }

    private IReadOnlyList<SoundStretch> FromTheFirstSound(int[] tones) => [.. Stretches(tones).SkipWhile(x => x.Tone is null)];

    private IEnumerable<(int Start, int End, bool Silent)> Runs()
    {
        for (int slice = 0; slice < _loudness.Length;)
        {
            int start = slice;
            bool silent = _loudness[slice] < _silentBelow;

            while (slice < _loudness.Length && _loudness[slice] < _silentBelow == silent)
            {
                slice++;
            }

            yield return (start, slice, silent);
        }
    }

    // One uninterrupted sound can still be two songs, if the second starts the moment the first ends.
    private void AddTones(List<SoundStretch> stretches, int startSlice, int endSlice, int[] tones)
    {
        int slicesPerWindow = (int)(ToneWindow / SliceLength);
        int? current = null;
        int currentStart = startSlice;

        for (int slice = startSlice; slice < endSlice; slice += slicesPerWindow)
        {
            // The last window can be short; it belongs to whatever was already playing.
            if (current is not null && slice + slicesPerWindow > endSlice)
            {
                break;
            }

            int tone = StrongestTone(slice, Math.Min(slice + slicesPerWindow, endSlice), tones);

            if (current is int playing && playing != tone)
            {
                stretches.Add(new SoundStretch(playing, currentStart * SliceLength, slice * SliceLength));
                currentStart = slice;
            }

            current = tone;
        }

        stretches.Add(new SoundStretch(current, currentStart * SliceLength, endSlice * SliceLength));
    }

    private int StrongestTone(int startSlice, int endSlice, int[] tones)
    {
        int perSlice = SamplesIn(SliceLength);
        ReadOnlySpan<float> samples = _samples.AsSpan(startSlice * perSlice, (endSlice - startSlice) * perSlice);
        int strongest = tones[0];
        double most = -1;

        foreach (int tone in tones)
        {
            double strength = StrengthOf(tone, samples);

            if (strength > most)
            {
                most = strength;
                strongest = tone;
            }
        }

        return strongest;
    }

    // Goertzel's algorithm: how strongly one frequency is present, without a whole Fourier transform.
    private double StrengthOf(int frequency, ReadOnlySpan<float> samples)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / _sampleRate);
        double previous = 0;
        double beforeThat = 0;

        foreach (float sample in samples)
        {
            double current = sample + coefficient * previous - beforeThat;
            beforeThat = previous;
            previous = current;
        }

        return previous * previous + beforeThat * beforeThat - coefficient * previous * beforeThat;
    }

    private int SamplesIn(TimeSpan length) => (int)(length.TotalSeconds * _sampleRate);
}
