using DeveUpdater.Tests;

namespace DeveUpdater.Core.Tests;

/// <summary>A game's own sound: .wav files of every usual kind, made into mono at Dampf's rate.</summary>
[TestClass]
public sealed class WavFileTests
{
    [TestMethod]
    public void EveryUsualKind_IsReadAsMono_AtTheRateAskedFor()
    {
        foreach (var (bits, floats, channels, rate, extensible) in new[] { (16, false, 1, 22050, false), (16, false, 2, 48000, false), (8, false, 1, 11025, false), (24, false, 2, 44100, false), (32, false, 1, 44100, false), (32, true, 2, 96000, false), (16, false, 2, 44100, true) })
        {
            string what = $"{bits}-bit{(floats ? " float" : string.Empty)}, {channels} channels, {rate} Hz{(extensible ? ", extensible" : string.Empty)}";
            var samples = WavFile.Decode(TestWav.Make(0.5, rate, channels, bits, floats, extensible), 44100, out var problem);
            Assert.IsNotNull(samples, what + ": " + problem);
            Assert.IsLessThan(5, Math.Abs(samples.Length - 22050), what + ": half a second at 44.1 kHz");
            Assert.IsTrue(samples.Max() is > 0.45f and < 0.55f, $"{what}: the tone's loudness ({samples.Max()})");
        }
    }

    [TestMethod]
    public void WhatIsNotASoundItCanPlay_IsRefused_WithTheReason()
    {
        Assert.IsNull(WavFile.Decode("ID3 an mp3"u8.ToArray(), 44100, out var mp3));
        StringAssert.Contains(mp3, "not a .wav file");
        Assert.IsNull(WavFile.Decode(TestWav.Make(16), 44100, out var tooLong));
        StringAssert.Contains(tooLong, "15 s at most");
        byte[] adpcm = TestWav.Make();
        adpcm[20] = 2; // MS ADPCM: compressed
        Assert.IsNull(WavFile.Decode(adpcm, 44100, out var compressed));
        StringAssert.Contains(compressed, "PCM");
        Assert.IsNull(WavFile.Decode(new byte[WavFile.MaxBytes + 1], 44100, out var huge));
        StringAssert.Contains(huge, "larger than");
    }
}
