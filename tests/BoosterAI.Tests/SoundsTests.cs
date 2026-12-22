using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The sound catalog and the volume scaling of the PCM data (#564).</summary>
public class SoundsTests
{
    private static short[] Samples(byte[] wav)
    {
        var pos = 12;
        while (pos + 8 <= wav.Length)
        {
            var size = BitConverter.ToInt32(wav, pos + 4);
            if (wav[pos] == 'd' && wav[pos + 1] == 'a' && wav[pos + 2] == 't' && wav[pos + 3] == 'a')
                return Enumerable.Range(0, size / 2).Select(i => BitConverter.ToInt16(wav, pos + 8 + i * 2)).ToArray();
            pos += 8 + size + (size & 1);
        }
        throw new InvalidOperationException("no data chunk");
    }

    [Fact]
    public void AllNotificationRecordingsAreDistinctShortPcmClipsThatCanBeMuted()
    {
        var clips = new HashSet<string>();
        foreach (var effect in Enum.GetValues<SoundEffect>())
        {
            var wav = SoundCatalog.Bytes(effect);
            Assert.True(clips.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(wav))));
            Assert.Equal(1, BitConverter.ToInt16(wav, 20)); // PCM
            Assert.Equal(1, BitConverter.ToInt16(wav, 22)); // mono
            Assert.Equal(44100, BitConverter.ToInt32(wav, 24));
            Assert.Equal(16, BitConverter.ToInt16(wav, 34));
            var samples = Samples(wav);
            Assert.InRange(samples.Length, 4410, 44100);
            Assert.InRange(samples.Max(s => Math.Abs((int)s)), 1000, 30000);
            Assert.All(Samples(SoundCatalog.Scale(wav, 0)), s => Assert.Equal(0, s));
        }
    }

    [Fact]
    public void FullVolumeKeepsTheDataUnchanged()
    {
        var wav = SoundCatalog.Bytes(SoundEffect.Question);
        Assert.Equal(wav, SoundCatalog.Scale(wav, 100));
    }

    [Fact]
    public void HalfVolumeHalvesEverySampleAndZeroIsSilent()
    {
        var wav = SoundCatalog.Bytes(SoundEffect.Question);
        var full = Samples(wav);
        var half = Samples(SoundCatalog.Scale(wav, 50));
        Assert.Equal(full.Length, half.Length);
        for (var i = 0; i < full.Length; i++) Assert.InRange(half[i] - full[i] / 2.0, -1, 1);
        Assert.Contains(full, v => Math.Abs(v) > 1000);
        Assert.All(Samples(SoundCatalog.Scale(wav, 0)), v => Assert.Equal(0, v));
    }

    [Fact]
    public void ScalingKeepsTheHeaderAndLeavesTheSourceAlone()
    {
        var wav = SoundCatalog.Bytes(SoundEffect.Finished);
        var copy = (byte[])wav.Clone();
        var scaled = SoundCatalog.Scale(wav, 30);
        Assert.Equal(copy, wav);
        Assert.Equal(wav.Length, scaled.Length);
        Assert.Equal(wav[..44], scaled[..44]);
        Assert.Equal(SoundCatalog.Scale(wav, 100), wav);
        Assert.Equal(SoundCatalog.Scale(wav, 250), wav);
    }

    [Fact]
    public void QuestionSoundIsBundledAndParsed()
    {
        Assert.Equal(SoundEffect.Question, SoundCatalog.Parse("question"));
        Assert.Equal("question.wav", SoundCatalog.FileName(SoundEffect.Question));
        Assert.True(SoundCatalog.Bytes(SoundEffect.Question).Length > 1000);
    }
}
