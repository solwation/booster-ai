using System.Diagnostics;
using System.Text;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class AssistantSpeechTests
{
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
        Assert.Equal(SpeechResult.MissingVoice, await AssistantSpeech.SpeakAsync("Hello", "", CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AssistantSpeech.SpeakAsync("Hello", "en", new CancellationToken(canceled: true)));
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
