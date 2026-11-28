namespace Lanyard.Shared.Audio;

// Stored by name in a voice preset's EffectsJson, so never rename one.
/// <summary>A sound applied to an announcement after the voice has spoken it.</summary>
public enum SpeechEffect
{
    /// <summary>A big echoing hall: repeats you can hear, with a long reverb behind them.</summary>
    ArenaEcho,

    /// <summary>A warm room reverb, for a softer, larger-than-life voice.</summary>
    HallReverb,

    /// <summary>A walkie-talkie or tannoy: thin, band-limited and a little driven.</summary>
    Radio,

    /// <summary>A metallic, ring-modulated robot voice.</summary>
    Robot
}

/// <summary>
/// The effects chain for spoken announcements: mono floats in, mono floats out, applied in order.
/// Pure maths with no NAudio, so it's unit tested and runs on the Linux server, where previews and
/// stored announcements are made; the kiosk plays the result as it would any recording.
/// </summary>
public static class SpeechEffects
{
    /// <summary>Applies the effects in order. Echoes and reverb lengthen the audio by their tail.</summary>
    public static float[] Apply(float[] samples, int sampleRate, IReadOnlyList<SpeechEffect> effects)
    {
        float[] current = samples;

        foreach (SpeechEffect effect in effects)
        {
            current = effect switch
            {
                SpeechEffect.ArenaEcho => ArenaEcho(current, sampleRate),
                SpeechEffect.HallReverb => Reverb(current, sampleRate, roomSize: 0.78, wet: 0.28, tailSeconds: 1.2),
                SpeechEffect.Radio => Radio(current, sampleRate),
                SpeechEffect.Robot => Robot(current, sampleRate),
                _ => current
            };
        }

        return current;
    }

    // 300-3400 Hz, the band a telephone or a cheap speaker carries, then pushed into soft
    // saturation so it crackles like a tannoy rather than just sounding quiet.
    private static float[] Radio(float[] input, int sampleRate)
    {
        BiQuadFilter highPass = BiQuadFilter.HighPass(sampleRate, 300);
        BiQuadFilter highPass2 = BiQuadFilter.HighPass(sampleRate, 300);
        BiQuadFilter lowPass = BiQuadFilter.LowPass(sampleRate, 3400);
        BiQuadFilter lowPass2 = BiQuadFilter.LowPass(sampleRate, 3400);

        float[] band = new float[input.Length];
        float peak = 0;

        for (int i = 0; i < input.Length; i++)
        {
            band[i] = lowPass2.Process(lowPass.Process(highPass2.Process(highPass.Process(input[i]))));
            peak = Math.Max(peak, Math.Abs(band[i]));
        }

        // Scaled to full level first, so every voice gets the same amount of crackle however loud
        // the engine spoke it.
        const double drive = 3.0;
        double norm = Math.Tanh(drive);
        double level = peak > 1e-4f ? 1.0 / peak : 1.0;

        for (int i = 0; i < band.Length; i++)
        {
            band[i] = (float)(Math.Tanh(band[i] * level * drive) / norm);
        }

        return band;
    }

    // Ring modulation at a low frequency gives the classic buzzing robot; a short comb on top adds
    // the metallic ring.
    private static float[] Robot(float[] input, int sampleRate)
    {
        const double carrierHz = 55;
        int combDelay = Math.Max(1, (int)(sampleRate * 0.006));
        float[] output = new float[input.Length];

        for (int i = 0; i < input.Length; i++)
        {
            double carrier = Math.Sin(2 * Math.PI * carrierHz * i / sampleRate);
            double ring = (input[i] * carrier * 0.85) + (input[i] * 0.15);
            double comb = i >= combDelay ? output[i - combDelay] * 0.45 : 0;
            output[i] = (float)(ring + comb);
        }

        return output;
    }

    // Distinct repeats a sports-hall PA makes, a reverb behind them, and a little extra bass.
    private static float[] ArenaEcho(float[] input, int sampleRate)
    {
        (double Seconds, float Gain)[] taps = [(0.19, 0.42f), (0.38, 0.24f), (0.57, 0.12f)];
        int tail = (int)(sampleRate * 0.6);
        float[] echoed = new float[input.Length + tail];

        for (int i = 0; i < input.Length; i++)
        {
            echoed[i] += input[i];

            foreach ((double seconds, float gain) in taps)
            {
                int at = i + (int)(sampleRate * seconds);
                echoed[at] += input[i] * gain;
            }
        }

        float[] reverbed = Reverb(echoed, sampleRate, roomSize: 0.84, wet: 0.32, tailSeconds: 1.6);

        BiQuadFilter warmth = BiQuadFilter.LowShelf(sampleRate, 150, 3);
        for (int i = 0; i < reverbed.Length; i++)
        {
            reverbed[i] = warmth.Process(reverbed[i]);
        }

        return reverbed;
    }

    // A Schroeder reverb: four parallel comb filters, then two all-pass filters to diffuse them.
    private static float[] Reverb(float[] input, int sampleRate, double roomSize, double wet, double tailSeconds)
    {
        int length = input.Length + (int)(sampleRate * tailSeconds);
        double scale = sampleRate / 44100.0;
        int[] combDelays = [(int)(1557 * scale), (int)(1617 * scale), (int)(1491 * scale), (int)(1422 * scale)];
        int[] allPassDelays = [(int)(225 * scale), (int)(556 * scale)];

        float[] combSum = new float[length];

        foreach (int delay in combDelays)
        {
            float[] line = new float[Math.Max(1, delay)];
            int index = 0;
            double damped = 0;

            for (int i = 0; i < length; i++)
            {
                float dry = i < input.Length ? input[i] : 0f;
                float delayed = line[index];

                // A gentle low-pass in the feedback makes the tail darker as it decays, like a room.
                damped = (delayed * 0.8) + (damped * 0.2);
                line[index] = (float)(dry + (damped * roomSize));
                index = (index + 1) % line.Length;

                combSum[i] += delayed / combDelays.Length;
            }
        }

        float[] diffused = combSum;

        foreach (int delay in allPassDelays)
        {
            float[] line = new float[Math.Max(1, delay)];
            int index = 0;
            float[] next = new float[length];

            for (int i = 0; i < length; i++)
            {
                float delayed = line[index];
                float x = diffused[i];
                next[i] = delayed - (0.5f * x);
                line[index] = x + (0.5f * delayed);
                index = (index + 1) % line.Length;
            }

            diffused = next;
        }

        float[] output = new float[length];

        for (int i = 0; i < length; i++)
        {
            float dry = i < input.Length ? input[i] : 0f;
            output[i] = (float)(dry + (diffused[i] * wet));
        }

        return output;
    }
}
