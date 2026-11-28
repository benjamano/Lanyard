using Lanyard.Application.Services.Speech;
using Lanyard.Shared.Audio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Speech;

[TestClass]
public class SpeechEffectsTests
{
    private const int Rate = 22050;

    private static float[] Tone(double frequency, double seconds, float amplitude = 0.5f) =>
        Enumerable.Range(0, (int)(Rate * seconds)).Select(i => amplitude * (float)Math.Sin(2 * Math.PI * frequency * i / Rate)).ToArray();

    private static double Rms(float[] samples, int from = 0, int? to = null)
    {
        int end = to ?? samples.Length;
        double sum = 0;
        for (int i = from; i < end; i++)
        {
            sum += samples[i] * samples[i];
        }

        return Math.Sqrt(sum / Math.Max(1, end - from));
    }

    [TestMethod]
    public void NoEffects_ReturnsTheSameSamples()
    {
        float[] tone = Tone(200, 0.1);

        Assert.AreSame(tone, SpeechEffects.Apply(tone, Rate, []));
    }

    [TestMethod]
    public void EveryEffect_TurnsSilenceIntoSilence_AndNeverShortensTheAudio()
    {
        float[] silence = new float[Rate / 2];

        foreach (SpeechEffect effect in Enum.GetValues<SpeechEffect>())
        {
            float[] output = SpeechEffects.Apply(silence, Rate, [effect]);

            Assert.IsTrue(output.Length >= silence.Length, $"{effect} shortened the audio");
            Assert.IsTrue(output.All(x => x == 0), $"{effect} made noise from silence");
        }
    }

    [TestMethod]
    public void Radio_CutsTheBass_ButKeepsTheMiddle()
    {
        double bass = Rms(SpeechEffects.Apply(Tone(80, 1), Rate, [SpeechEffect.Radio]), Rate / 4);
        double middle = Rms(SpeechEffects.Apply(Tone(1000, 1), Rate, [SpeechEffect.Radio]), Rate / 4);

        // Over 20 dB quieter.
        Assert.IsTrue(bass < middle / 10, $"bass {bass:0.000} vs middle {middle:0.000}");
    }

    [TestMethod]
    public void ArenaEcho_AndHallReverb_LeaveATailAfterTheWordsStop()
    {
        float[] burst = Tone(300, 0.2);

        foreach (SpeechEffect effect in new[] { SpeechEffect.ArenaEcho, SpeechEffect.HallReverb })
        {
            float[] output = SpeechEffects.Apply(burst, Rate, [effect]);

            Assert.IsTrue(output.Length > burst.Length + (Rate / 2), $"{effect} has no tail");
            Assert.IsTrue(Rms(output, burst.Length, burst.Length + (Rate / 4)) > 0.005, $"{effect}'s tail is silent");
            Assert.IsTrue(output.All(float.IsFinite), $"{effect} produced NaN or infinity");
        }
    }

    [TestMethod]
    public void Robot_ChangesTheSound_WithoutChangingTheLength()
    {
        float[] tone = Tone(200, 0.5);
        float[] output = SpeechEffects.Apply(tone, Rate, [SpeechEffect.Robot]);

        Assert.AreEqual(tone.Length, output.Length);
        Assert.IsTrue(tone.Zip(output).Any(p => Math.Abs(p.First - p.Second) > 0.05));
    }

    [TestMethod]
    public void EffectsJson_RoundTripsByName_AndIgnoresUnknownOrBrokenValues()
    {
        string json = SpeechEffectCatalogue.Serialize([SpeechEffect.Radio, SpeechEffect.ArenaEcho, SpeechEffect.Radio]);

        Assert.AreEqual("[\"Radio\",\"ArenaEcho\"]", json);
        CollectionAssert.AreEqual(new[] { SpeechEffect.Radio, SpeechEffect.ArenaEcho }, SpeechEffectCatalogue.Parse(json).ToArray());
        Assert.AreEqual(0, SpeechEffectCatalogue.Parse("[\"Kazoo\"]").Count);
        Assert.AreEqual(0, SpeechEffectCatalogue.Parse("not json").Count);
        Assert.AreEqual(0, SpeechEffectCatalogue.Parse(null).Count);
    }

    [TestMethod]
    public void Templates_UseRealVoices_AndSettingsInRange()
    {
        foreach (VoicePresetTemplate template in VoicePresetTemplates.All)
        {
            Assert.IsNotNull(SpeechVoiceCatalogue.Find(template.VoiceId), template.Name);
            Assert.IsTrue(template.Rate is >= SpeechRules.MinRate and <= SpeechRules.MaxRate, template.Name);
            Assert.IsTrue(template.Pitch is >= SpeechRules.MinPitch and <= SpeechRules.MaxPitch, template.Name);
        }
    }

    [TestMethod]
    public void Radio_CrackleIsTheSame_HoweverLoudTheVoiceWas()
    {
        float[] quiet = SpeechEffects.Apply(Tone(1000, 0.5, amplitude: 0.1f), Rate, [SpeechEffect.Radio]);
        float[] loud = SpeechEffects.Apply(Tone(1000, 0.5, amplitude: 0.9f), Rate, [SpeechEffect.Radio]);

        Assert.AreEqual(Rms(loud, Rate / 4), Rms(quiet, Rate / 4), 0.02);
    }
}

