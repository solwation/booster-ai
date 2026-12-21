using System.Diagnostics;
using System.Text;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class AssistantSpeechTests
{
    [Fact]
    public void VolumeScalesQuietSpeechAndLimitsPeaksWithoutWrapping()
    {
        short[] original = [short.MinValue, -22000, -1000, 0, 1000, 22000, short.MaxValue];
        short[] At(int percent)
        {
            var samples = original.ToArray();
            AssistantSpeech.ApplyVolume(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()), percent);
            return samples;
        }
        Assert.Equal(original, At(100));
        Assert.All(At(-1), sample => Assert.Equal(0, sample));
        Assert.Equal((short)-500, At(50)[2]);
        var loud = At(200);
        Assert.Equal(loud, At(int.MaxValue));
        Assert.Equal(new short[] { -2000, 0, 2000 }, loud[2..5]);
        Assert.InRange(loud[5], (short)22001, (short)32766);
        Assert.Equal(-loud[5], loud[1]);
        Assert.Equal(short.MinValue, loud[0]);
        Assert.Equal(short.MaxValue, loud[^1]);
    }

    [Fact]
    public void WindowsWaveKeepsTheVoiceRateAndExtractsOnlyCompleteMonoSamples()
    {
        var wave = Convert.FromHexString("524946462A00000057415645666D74201200000001000100803E0000007D0000020010000000646174610400000001020304");
        Assert.True(AssistantSpeech.TryReadWave(wave, out var pcm, out var rate));
        Assert.Equal(16000, rate);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, pcm);
        Assert.False(AssistantSpeech.TryReadWave(wave[..^1], out _, out _));
        wave[22] = 2;
        Assert.False(AssistantSpeech.TryReadWave(wave, out _, out _));
    }

    [Theory]
    // Swedish and English sentences, whatever the fallback.
    [InlineData("Allt går bra. Fliken Atlas väntar på ditt svar.", "en", "sv")]
    [InlineData("Testerna är klara och bygget lyckades.", "en", "sv")]
    [InlineData("All tests pass. The Atlas tab is waiting for your answer.", "sv", "en")]
    [InlineData("Done. Nothing needs you right now.", "sv", "en")]
    [InlineData("It’s still working on the migration and hasn’t failed yet.", "sv", "en")]
    // Mixed text follows the language that carries the sentence, not quoted English terms or names.
    [InlineData("Boreal väntar på godkännande av \"git push --force\" till origin/main.", "en", "sv")]
    [InlineData("Fliken kör npm test och verkar fastna i en build loop.", "en", "sv")]
    [InlineData("The agent asks: \"Ska jag fortsätta?\" and waits for the user.", "sv", "en")]
    // Code, paths, URLs and identifiers count for nothing; the Swedish file name below must not make English text Swedish.
    [InlineData("The build failed in src/Åtgärder/Översikt.cs at line 42 of the tests.", "sv", "en")]
    [InlineData("Bygget misslyckades, se loggen på https://example.com/the/build/log and kör `dotnet test --filter AssistantMonitorTests`.", "en", "sv")]
    // Too short, names only or only code: the app's language decides.
    [InlineData("OK.", "sv", "sv")]
    [InlineData("OK.", "en", "en")]
    [InlineData("Atlas, Boreal", "en", "en")]
    [InlineData("", "sv", "sv")]
    [InlineData("src/BoosterAI/AssistantSpeech.cs:42 `var x = new Foo();`", "en", "en")]
    [InlineData("src/BoosterAI/AssistantSpeech.cs:42 `var x = new Foo();`", "sv", "sv")]
    // A tie also falls back.
    [InlineData("Klart. Done.", "en", "en")]
    [InlineData("Klart. Done.", "sv", "sv")]
    public void DetectsSwedishOrEnglishLocallyAndFallsBackWhenUnclear(string text, string fallback, string expected) =>
        Assert.Equal(expected, AssistantSpeech.DetectLanguage(text, fallback));

    [Fact]
    public void MacPrefersQualityWithinTheRequestedLanguageAndKeepsTheFullVoiceName()
    {
        const string voices = """
            Albert              en_US    # Hello
            Alva                sv_SE    # Hej
            Samantha            en_US    # Hello
            Test Voice (Enhanced) sv_SE  # Hej
            Other (Premium)     fr_FR    # Bonjour
            """;
        Assert.Equal("Test Voice (Enhanced)", AssistantSpeech.MacVoice(voices, "sv"));
        Assert.Equal("Samantha", AssistantSpeech.MacVoice(voices, "en"));
        Assert.Null(AssistantSpeech.MacVoice("Samantha en_US  # Hello", "sv"));
    }

    [Fact]
    public void PiperReadsTheVoiceLanguageAndSampleRateAndSkipsBrokenModels()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            void Model(string name, string json)
            {
                var path = Path.Combine(dir.FullName, name + ".onnx");
                File.WriteAllBytes(path, []);
                File.WriteAllText(path + ".json", json);
            }

            Model("broken", "{");
            Model("invalid", """{"language":{"code":"sv_SE"},"audio":{"sample_rate":0}}""");
            Model("sv", """{"language":{"code":"en_US"},"audio":{"sample_rate":16000}}""");
            Assert.Null(AssistantSpeech.PiperVoice("sv", [dir.FullName]));
            Model("swedish", """{"language":{"code":"sv_SE"},"audio":{"sample_rate":22050}}""");
            Assert.Equal((Path.Combine(dir.FullName, "swedish.onnx"), 22050), AssistantSpeech.PiperVoice("sv", [dir.FullName]));
            Assert.Equal((Path.Combine(dir.FullName, "sv.onnx"), 16000), AssistantSpeech.PiperVoice("en", [dir.FullName]));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnsupportedLanguagesAndCancelledRequestsNeverStartPlayback()
    {
        Assert.Equal(SpeechResult.MissingVoice, await AssistantSpeech.SpeakAsync("Hello", "", 100, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AssistantSpeech.SpeakAsync("Hello", "en", 100, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task ProcessInputIsPlainUtf8AndCancellationReapsTheChild()
    {
        if (OperatingSystem.IsWindows()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var input = Encoding.UTF8.GetBytes("åäö $HOME ' $(exit 1)");
        var echo = await AssistantSpeech.Run(Prerequisites.Hidden("/bin/cat", []), input, limit.Token);
        Assert.Equal(0, echo.Code);
        Assert.Equal(input, echo.Output);

        var dir = Directory.CreateTempSubdirectory();
        var pidPath = Path.Combine(dir.FullName, "pid");
        var start = Prerequisites.Hidden("/bin/sh", ["-c", "echo $$ > pid && exec sleep 600"]);
        start.WorkingDirectory = dir.FullName;
        var task = AssistantSpeech.Run(start, [], limit.Token);
        try
        {
            while (!File.Exists(pidPath) || new FileInfo(pidPath).Length == 0)
                await Task.Delay(10, limit.Token);
            using var child = Process.GetProcessById(int.Parse(File.ReadAllText(pidPath)));
            limit.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(child.HasExited);
        }
        finally
        {
            limit.Cancel();
            try { await task; }
            catch (OperationCanceledException) { }
            dir.Delete(recursive: true);
        }
    }
}
