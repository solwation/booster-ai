using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The embedded read-aloud voice (#706): pinned manifest, source and language choice, cancellation and process cleanup.</summary>
[Collection(ConfigFileCollection.Name)] // EmbeddedSpeechServices.Speech is process-wide; tests here replace it (#758).
public sealed class EmbeddedSpeechTests
{
    private static string NewDirectory() => Directory.CreateTempSubdirectory("booster-speech-").FullName;

    /// <summary>Marks a voice as prepared without downloading it: empty pinned files, the engine and the marker.</summary>
    private static void FakePrepared(EmbeddedSpeech speech, EmbeddedSpeechVoice voice)
    {
        foreach (var file in voice.Files)
        {
            var path = speech.ModelFilePath(voice, file.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
        }
        var engine = Path.Combine(speech.DirectoryPath, "node_modules", "sherpa-onnx-node");
        Directory.CreateDirectory(engine);
        File.WriteAllText(Path.Combine(engine, "package.json"), "{}");
        File.WriteAllText(Path.Combine(speech.DirectoryPath, voice.PreparedMarkerName), voice.PreparedVersion);
    }

    private static ProcessStartInfo Bash(string script, params string[] args)
    {
        var info = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        info.ArgumentList.Add("fixture");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static async Task WaitGone(int pid)
    {
        for (var i = 0; i < 200 && Directory.Exists("/proc/" + pid); i++) await Task.Delay(25);
        Assert.False(Directory.Exists("/proc/" + pid), "process " + pid + " is still running");
    }

    [Fact]
    public void ManifestPinsEveryFileInBothCatalogsAndTheEngineVersion()
    {
        var directory = NewDirectory();
        try
        {
            var speech = new EmbeddedSpeech(directory);
            speech.Extract();
            var prepare = File.ReadAllText(Path.Combine(directory, "speech-prepare.mjs"));
            Assert.Equal(["sv", "en", "sv-female", "en-male"], EmbeddedSpeechVoices.All.Select(v => v.Id));
            foreach (var voice in EmbeddedSpeechVoices.All)
            {
                Assert.Matches("^[0-9a-f]{40}$", voice.Revision);
                Assert.Contains($"repo: '{voice.Repo}'", prepare);
                Assert.Contains($"revision: '{voice.Revision}'", prepare);
                Assert.Contains($"model: '{voice.Model}'", prepare);
                Assert.Contains(voice.Files, f => f.RelativePath == voice.Model);
                Assert.Contains(voice.Files, f => f.RelativePath == "tokens.txt");
                foreach (var file in voice.Files)
                {
                    Assert.Matches("^[0-9a-f]{64}$", file.Sha256);
                    Assert.Contains($"'{file.RelativePath}': Object.freeze({{ size: {file.Bytes}, sha256: '{file.Sha256}' }})", prepare);
                }
                // About 60 MB per language, as approved in the issue.
                Assert.InRange(voice.TotalBytes, 60_000_000, 70_000_000);
            }
            Assert.Equal(63_967_696, EmbeddedSpeechVoices.Swedish.TotalBytes);
            Assert.Equal(64_394_726, EmbeddedSpeechVoices.English.TotalBytes);
            using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "package.json")));
            Assert.Equal("1.13.8", package.RootElement.GetProperty("dependencies").GetProperty("sherpa-onnx-node").GetString());
            Assert.StartsWith("sherpa-onnx-node-1.13.8:", EmbeddedSpeechVoices.RuntimeVersion);
            using var lockFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "package-lock.json")));
            var packages = lockFile.RootElement.GetProperty("packages");
            foreach (var name in new[] { "sherpa-onnx-node", "sherpa-onnx-linux-x64", "sherpa-onnx-linux-arm64", "sherpa-onnx-darwin-arm64" })
            {
                var entry = packages.GetProperty("node_modules/" + name);
                Assert.Equal("1.13.8", entry.GetProperty("version").GetString());
                Assert.StartsWith("sha512-", entry.GetProperty("integrity").GetString());
            }
            // Offline synthesis: the host forbids network access and only reads the pinned voice.
            var host = File.ReadAllText(Path.Combine(directory, "speech-host.mjs"));
            Assert.Contains("globalThis.fetch = () =>", host);
            Assert.Contains("voiceFileProblems(CACHE_DIR, spec)", host);
            Assert.DoesNotContain("console.", host);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(null, "embedded")]
    [InlineData("", "embedded")]
    [InlineData("bogus", "embedded")]
    [InlineData("Embedded", "embedded")]
    [InlineData(" SYSTEM ", "system")]
    public void SourceDefaultsToTheEmbeddedVoice(string? stored, string expected)
    {
        Assert.Equal(expected, EmbeddedSpeechVoices.NormalizeSource(stored));
        Assert.Equal("embedded", new AppConfig().AssistantSpeechSource);
        Assert.Equal("embedded", ConfigStore.Parse("""{"AssistantReadAloud":true}""")!.AssistantSpeechSource);
        Assert.Equal("system", ConfigStore.Parse("""{"AssistantSpeechSource":"system"}""")!.AssistantSpeechSource);
        Assert.Equal("embedded", ConfigStore.Parse("""{"AssistantSpeechSource":"cloud"}""")!.AssistantSpeechSource);
    }

    internal sealed class FakeSpeech : IEmbeddedSpeech
    {
        internal readonly List<(string Distro, string Text, string Language)> Spoken = [];
        internal readonly HashSet<string> Prepared = [];
        internal TaskCompletionSource<SpeechResult>? Gate;
        internal CancellationToken Token;
        internal int Stops;
        internal int Volume;
        public bool IsPrepared(string language) => Prepared.Contains(language);
        public EmbeddedSpeechStatus GetStatus(string language) =>
            new(language, Prepared.Contains(language), true, Prepared.Contains(language) ? 0 : 1000, 1000);
        public Task PrepareAsync(string wslDistro, string language, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
        { Prepared.Add(language); return Task.CompletedTask; }
        public Task<SpeechResult> SpeakAsync(string wslDistro, string text, string language, int volume, CancellationToken cancellation)
        {
            Volume = volume;
            Spoken.Add((wslDistro, text, language));
            Token = cancellation;
            return Gate?.Task ?? Task.FromResult(Prepared.Contains(language) ? SpeechResult.Spoken : SpeechResult.NotPrepared);
        }
        public Task StopAsync() { Stops++; return Task.CompletedTask; }
    }

    [Theory]
    [InlineData("default", "sv", "en")]
    [InlineData("female", "sv-female", "en")]
    [InlineData("male", "sv", "en-male")]
    public async Task SpeechGenderFollowsBothLanguagesAndUsesDistinctDownloads(string gender, string swedish, string english)
    {
        Assert.Equal("default", ConfigStore.Parse("""{"AssistantSpeechGender":"bad"}""")!.AssistantSpeechGender);
        if (!PlatformSupport.Voice) return;
        var previous = EmbeddedSpeechServices.Speech;
        var fake = new FakeSpeech();
        EmbeddedSpeechServices.Speech = fake;
        try
        {
            var cfg = new AppConfig { CheckForUpdates = false, AssistantReadAloud = true, AssistantMonitor = true };
            var vm = new MainViewModel(cfg) { SpeechGender = new(gender) };
            Assert.Equal(gender, cfg.AssistantSpeechGender);
            Assert.Equal(gender, ConfigStore.Parse(JsonSerializer.Serialize(cfg))!.AssistantSpeechGender);
            Assert.Equal([swedish, english], vm.EmbeddedSpeechVoiceOptions.Select(o => o.Voice.Id));
            vm.ShowMissingVoiceNotice("embedded", "sv");
            await vm.DownloadNoticeVoiceAsync();
            Assert.Equal(swedish, Assert.Single(fake.Prepared));
            await vm.PrepareEmbeddedSpeechAsync(english);
            foreach (var language in new[] { "sv", "en" })
            {
                vm.SpeechLanguage = new(language);
                vm.PreviewSpeech();
                await vm.SpeechRun;
                Assert.Null(vm.SpeechError);
            }
            Assert.Equal([swedish, english], fake.Spoken.Select(s => s.Language));
            vm.SpeechLanguage = new("auto");
            foreach (var message in new[] { "Det är klart och alla tester är klara.", "The tests are done and the build is ready." })
            {
                vm.ApplyMonitorAnswer(new(message, []), [], "auto");
                await vm.SpeechRun;
            }
            Assert.Equal([swedish, english, swedish, english], fake.Spoken.Select(s => s.Language));
            await vm.StopEmbeddedSpeechAsync();
        }
        finally { EmbeddedSpeechServices.Speech = previous; }
    }

    [Fact]
    public async Task TheEmbeddedVoiceReadsInTheChosenLanguageAndAMissingDownloadSaysWhereToGetIt()
    {
        if (!PlatformSupport.Voice) return;
        var previous = EmbeddedSpeechServices.Speech;
        var fake = new FakeSpeech();
        EmbeddedSpeechServices.Speech = fake;
        try
        {
            var vm = new MainViewModel(new AppConfig { WslDistro = "Ubuntu", CheckForUpdates = false, AssistantReadAloud = true, AssistantSpeechLanguage = "en" });
            Assert.True(vm.SpeechSourceEmbedded);
            Assert.False(vm.SpeechSourceSystem);
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Equal(("Ubuntu", Loc.Table("en")["assistant.speech.sample"], "en"), Assert.Single(fake.Spoken));
            Assert.Equal(Loc.Format("assistant.speech.embedded.missing",
                Loc.Format("assistant.speech.embedded.voice", Loc.Get("language.en"), EmbeddedSpeechVoices.English.DisplayName)), vm.SpeechError);

            // An approved download per language; the options show which one is ready.
            Assert.All(vm.EmbeddedSpeechVoiceOptions, o => Assert.True(o.CanDownload));
            await vm.PrepareEmbeddedSpeechAsync("en");
            Assert.Equal(new[] { "en" }, fake.Prepared);
            Assert.True(vm.EmbeddedSpeechVoiceOptions.Single(o => o.Language == "en").IsPrepared);
            Assert.False(vm.EmbeddedSpeechVoiceOptions.Single(o => o.Language == "sv").IsPrepared);
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Null(vm.SpeechError);
            Assert.Equal(2, fake.Spoken.Count);

            vm.SpeechLanguage = new("sv");
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Equal("sv", fake.Spoken[^1].Language);
            await vm.StopEmbeddedSpeechAsync();
            Assert.Equal(1, fake.Stops);
        }
        finally { EmbeddedSpeechServices.Speech = previous; }
    }

    [Fact]
    public async Task SwitchingTheSourceStopsPlaybackAndIgnoresItsLateResult()
    {
        if (!PlatformSupport.Voice) return;
        var previous = EmbeddedSpeechServices.Speech;
        var fake = new FakeSpeech { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        fake.Prepared.Add("sv");
        EmbeddedSpeechServices.Speech = fake;
        try
        {
            var vm = new MainViewModel(new AppConfig { CheckForUpdates = false, AssistantReadAloud = true });
            vm.PreviewSpeech();
            Assert.False(vm.SpeechRun.IsCompleted);
            vm.SpeechSourceSystem = true;
            Assert.True(fake.Token.IsCancellationRequested);
            Assert.True(vm.SpeechSourceSystem);
            Assert.False(vm.SpeechSourceEmbedded);
            fake.Gate.SetResult(SpeechResult.Failed);
            await vm.SpeechRun;
            Assert.Null(vm.SpeechError);
            Assert.Equal(EmbeddedSpeechVoices.System, vm.EffectiveSpeechSource);
            // The system source never calls the embedded voice: a test replacement keeps the real system voices silent.
            List<string> system = [];
            vm.Speak = (text, _, _) => { system.Add(text); return Task.FromResult(SpeechResult.Spoken); };
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Single(fake.Spoken);
            Assert.Single(system);
        }
        finally { EmbeddedSpeechServices.Speech = previous; }
    }

    [Fact]
    public void ErrorKeysMatchTheResult()
    {
        Assert.Equal("assistant.speech.embedded.missing", MainViewModel.SpeechErrorKey(SpeechResult.NotPrepared));
        Assert.Equal("assistant.speech.missing", MainViewModel.SpeechErrorKey(SpeechResult.MissingVoice));
        Assert.Equal("assistant.speech.failed", MainViewModel.SpeechErrorKey(SpeechResult.Failed));
        Assert.Equal("assistant.speech.embedded.playFailed", MainViewModel.SpeechErrorKey(SpeechResult.Failed, embedded: true));
        Assert.Equal("assistant.speech.embedded.incompleteMissing", MainViewModel.SpeechErrorKey(SpeechResult.NotPrepared, true, incomplete: true));
    }

    /// <summary>#774: a current marker with a missing or damaged file is incomplete; no marker, or an old one, is not.</summary>
    [Fact]
    public void AMarkerWithAMissingModelFileIsIncompleteNotNeverDownloaded()
    {
        var directory = NewDirectory();
        try
        {
            var speech = new EmbeddedSpeech(directory, (_, _) => throw new InvalidOperationException());
            var joe = EmbeddedSpeechVoices.Joe;
            Assert.False(speech.GetStatus(joe.Id).IsIncomplete);
            FakePrepared(speech, joe);
            Assert.True(speech.IsPrepared(joe.Id));
            Assert.False(speech.GetStatus(joe.Id).IsIncomplete);
            File.Delete(speech.ModelFilePath(joe, joe.Model));
            Assert.False(speech.IsPrepared(joe.Id));
            var status = speech.GetStatus(joe.Id);
            Assert.False(status.IsPrepared);
            Assert.True(status.IsIncomplete);
            Assert.True(status.RemainingBytes >= joe.Files[0].Bytes);
            // Another voice is unaffected.
            Assert.False(speech.GetStatus(EmbeddedSpeechVoices.English.Id).IsIncomplete);
            // An old marker (another runtime) asks for a new download, as before.
            File.WriteAllText(Path.Combine(directory, joe.PreparedMarkerName), "old");
            Assert.False(speech.GetStatus(joe.Id).IsIncomplete);
            File.Delete(Path.Combine(directory, joe.PreparedMarkerName));
            Assert.False(speech.GetStatus(joe.Id).IsIncomplete);
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>#774: the incomplete status reads as such, with a button that downloads what is missing.</summary>
    [Fact]
    public void AnIncompleteVoiceShowsItsStateAndADownloadForWhatIsMissing()
    {
        var option = new EmbeddedSpeechVoiceOption(EmbeddedSpeechVoices.Joe);
        var joe = EmbeddedSpeechVoices.Joe;
        option.Update(new(joe.Id, false, true, joe.Files[0].Bytes, joe.TotalBytes, IsIncomplete: true), busy: false, supported: true);
        Assert.Equal(Loc.Format("assistant.speech.embedded.incomplete", VoiceSpeechModels.FormatApproxSize(joe.Files[0].Bytes)), option.Status);
        Assert.Equal(Loc.Get("assistant.speech.embedded.downloadMissing"), option.DownloadText);
        Assert.True(option.IsIncomplete);
        Assert.False(option.IsStatusMuted);
        Assert.True(option.CanDownload);
        option.Update(new(joe.Id, false, true, 0, joe.TotalBytes, IsIncomplete: true), busy: true, supported: true);
        Assert.Equal(Loc.Get("assistant.speech.embedded.damaged"), option.Status);
        Assert.False(option.CanDownload);
        option.Update(new(joe.Id, false, true, joe.TotalBytes, joe.TotalBytes), busy: false, supported: true);
        Assert.False(option.IsIncomplete);
        Assert.Equal(Loc.Get("assistant.speech.embedded.download"), option.DownloadText);
        Assert.Equal(Loc.Format("assistant.speech.embedded.needsDownload", VoiceSpeechModels.FormatApproxSize(joe.TotalBytes)), option.Status);
    }

    [Fact]
    public async Task NothingRunsBeforeTheVoiceIsPrepared()
    {
        var directory = NewDirectory();
        try
        {
            var started = 0;
            var speech = new EmbeddedSpeech(directory, (_, _) => { started++; throw new InvalidOperationException(); },
                (_, _, _) => throw new InvalidOperationException());
            Assert.False(speech.IsPrepared("sv"));
            Assert.Equal(SpeechResult.NotPrepared, await speech.SpeakAsync("", "Hej", "sv", 100, CancellationToken.None));
            Assert.Equal(SpeechResult.MissingVoice, await speech.SpeakAsync("", "Bonjour", "fr", 100, CancellationToken.None));
            var status = speech.GetStatus("sv");
            Assert.False(status.IsPrepared);
            Assert.False(status.EngineReady);
            Assert.Equal(EmbeddedSpeechVoices.Swedish.TotalBytes, status.RemainingBytes);
            // A marker for another runtime version does not count.
            FakePrepared(speech, EmbeddedSpeechVoices.Swedish);
            Assert.True(speech.IsPrepared("sv"));
            File.WriteAllText(Path.Combine(directory, EmbeddedSpeechVoices.Swedish.PreparedMarkerName), "old");
            Assert.False(speech.IsPrepared("sv"));
            Assert.Equal(0, started);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheTextIsNeverOnTheCommandLine(bool windows)
    {
        var info = EmbeddedSpeech.BuildStartInfo(windows, "My distro", "/mnt/c/Speech folder/$(bad)", false, "sv");
        Assert.Equal(windows ? "wsl.exe" : "bash", info.FileName);
        Assert.Equal(["speech-host.mjs", "run", "sv"], info.ArgumentList.TakeLast(3));
        Assert.Contains("/mnt/c/Speech folder/$(bad)", info.ArgumentList);
        Assert.Empty(info.StandardInputEncoding!.GetPreamble());
        Assert.Equal("prepare", EmbeddedSpeech.BuildStartInfo(windows, "d", "/x", true, "en").ArgumentList[^2]);
        Assert.Throws<ArgumentException>(() => EmbeddedSpeech.BuildStartInfo(windows, "d", "/x", false, "fr"));
    }

    [Theory]
    [InlineData("""{"type":"audio","rate":22050,"pcm":"AAAB"}""", false)]
    [InlineData("""{"type":"audio","rate":4000,"pcm":"AAAA"}""", false)]
    [InlineData("""{"type":"audio","rate":22050,"pcm":""}""", false)]
    [InlineData("""{"type":"surprise"}""", false)]
    [InlineData("not json", false)]
    [InlineData("""{"type":"audio","rate":22050,"pcm":"AAAAAA=="}""", true)]
    public void RepliesAreValidated(string line, bool valid)
    {
        if (valid)
        {
            var reply = EmbeddedSpeech.Parse(line);
            Assert.Equal(("audio", 22050), (reply.Type, reply.Rate));
            Assert.Equal(new byte[4], reply.Pcm);
        }
        else Assert.ThrowsAny<InvalidOperationException>(() => EmbeddedSpeech.Parse(line));
    }

    [Fact]
    public void LinuxPlaysRawPcmFromStdin()
    {
        var pulse = EmbeddedSpeechPlayer.LinuxPlayer(22050, tool => "/usr/bin/" + tool)!.Value;
        Assert.Equal("/usr/bin/paplay", pulse.Tool);
        Assert.Equal(["--raw", "--format=s16le", "--channels=1", "--rate=22050"], pulse.Args);
        var alsa = EmbeddedSpeechPlayer.LinuxPlayer(16000, tool => tool == "aplay" ? "/usr/bin/aplay" : null)!.Value;
        Assert.Equal(["-q", "-t", "raw", "-f", "S16_LE", "-c", "1", "-r", "16000"], alsa.Args);
        Assert.Null(EmbeddedSpeechPlayer.LinuxPlayer(16000, _ => null));
    }

    /// <summary>A fake worker: ready, then for each speak line one audio reply; its pid goes to a file.</summary>
    private const string Worker = """
        echo $$ > "$1"
        printf '%s\n' '{"type":"ready"}'
        while IFS= read -r line; do
          case "$line" in
            *'"type":"speak"'*) printf '%s\n' "$line" >> "$1.lines"; printf '%s\n' '{"type":"audio","rate":22050,"pcm":"AAABAAIA"}' ;;
          esac
        done
        """;

    [LinuxFact]
    public async Task SpeakingKeepsOneWorkerUntilStoppedAndClosingItsInputEndsIt()
    {
        var directory = NewDirectory();
        var pidPath = Path.Combine(directory, "pid");
        EmbeddedSpeech? speech = null;
        try
        {
            List<(byte[], int)> played = [];
            speech = new EmbeddedSpeech(directory, (prepare, language) => { Assert.False(prepare); return Bash(Worker, pidPath); },
                (pcm, rate, _) => { played.Add((pcm, rate)); return Task.FromResult(true); });
            FakePrepared(speech, EmbeddedSpeechVoices.Swedish);
            const string text = "Å, Ä och Ö: fliken $(Atlas) väntar \"nu\".";
            Assert.Equal(SpeechResult.Spoken, await speech.SpeakAsync("Ubuntu", text, "sv", 100, CancellationToken.None));
            var pid = int.Parse(File.ReadAllText(pidPath));
            Assert.Equal(SpeechResult.Spoken, await speech.SpeakAsync("Ubuntu", "Två", "sv", 200, CancellationToken.None));
            Assert.Equal(pid, int.Parse(File.ReadAllText(pidPath)));
            Assert.True(speech.HasWorker);
            Assert.Equal(2, played.Count);
            Assert.Equal(new byte[] { 0, 0, 1, 0, 2, 0 }, played[0].Item1);
            Assert.Equal(22050, played[0].Item2);
            Assert.Equal(new byte[] { 0, 0, 2, 0, 4, 0 }, played[1].Item1);
            var lines = File.ReadAllLines(pidPath + ".lines");
            Assert.Equal(text, JsonDocument.Parse(lines[0]).RootElement.GetProperty("text").GetString());
            await speech.StopAsync();
            Assert.False(speech.HasWorker);
            await WaitGone(pid);
        }
        finally
        {
            if (speech is not null) await speech.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [LinuxFact]
    public async Task CancellingASynthesisKillsAWorkerThatIgnoresItsInput()
    {
        var directory = NewDirectory();
        var pidPath = Path.Combine(directory, "pid");
        try
        {
            // Never answers and ignores input EOF: only the bounded kill fallback ends it.
            const string stuck = """echo $$ > "$1"; printf '%s\n' '{"type":"ready"}'; trap '' HUP; exec sleep 600""";
            var speech = new EmbeddedSpeech(directory, (_, _) => Bash(stuck, pidPath), (_, _, _) => Task.FromResult(true));
            FakePrepared(speech, EmbeddedSpeechVoices.English);
            using var cancel = new CancellationTokenSource();
            var task = speech.SpeakAsync("", "Hello", "en", 100, cancel.Token);
            while (!File.Exists(pidPath) || new FileInfo(pidPath).Length == 0) await Task.Delay(10);
            var pid = int.Parse(File.ReadAllText(pidPath));
            await Task.Delay(100);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.False(speech.HasWorker);
            await WaitGone(pid);
        }
        finally { Directory.Delete(directory, true); }
    }

    [LinuxFact]
    public async Task CancellingPlaybackStopsItAndKeepsTheLoadedVoice()
    {
        var directory = NewDirectory();
        var pidPath = Path.Combine(directory, "pid");
        try
        {
            var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var speech = new EmbeddedSpeech(directory, (_, _) => Bash(Worker, pidPath), async (_, _, ct) =>
            {
                playing.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return true;
            });
            FakePrepared(speech, EmbeddedSpeechVoices.Swedish);
            using var cancel = new CancellationTokenSource();
            var task = speech.SpeakAsync("", "Hej", "sv", 100, cancel.Token);
            await playing.Task;
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(speech.HasWorker);
            var pid = int.Parse(File.ReadAllText(pidPath));
            await speech.StopAsync();
            await WaitGone(pid);
        }
        finally { Directory.Delete(directory, true); }
    }

    [LinuxFact]
    public async Task PreparationReportsProgressWritesTheMarkerAndMapsNodeErrors()
    {
        var directory = NewDirectory();
        try
        {
            const string ok = """
                printf '%s\n' '{"type":"progress","stage":"dependencies"}' '{"type":"progress","stage":"model","file":"sv_SE-nst-medium.onnx","loaded":10,"total":100}' '{"type":"progress","stage":"verifying"}' '{"type":"prepared"}'
                """;
            var speech = new EmbeddedSpeech(directory, (prepare, language) => { Assert.True(prepare); Assert.Equal("sv", language); return Bash(ok); });
            FakePrepared(speech, EmbeddedSpeechVoices.Swedish);
            File.Delete(Path.Combine(directory, EmbeddedSpeechVoices.Swedish.PreparedMarkerName));
            List<VoicePreparationProgress> seen = [];
            await speech.PrepareAsync("", "sv", new SyncProgress(seen.Add), CancellationToken.None);
            Assert.True(speech.IsPrepared("sv"));
            Assert.Contains(seen, p => p.Stage == VoicePreparationStage.Model && p.Percent == 10);
            Assert.Equal(VoicePreparationStage.Ready, seen[^1].Stage);
            Assert.True(File.Exists(Path.Combine(directory, "speech-host.mjs")));

            var node = new EmbeddedSpeech(directory, (_, _) => Bash("""printf '%s\n' '{"type":"node"}'; exit 1"""));
            var error = await Assert.ThrowsAsync<EmbeddedSpeechException>(() => node.PrepareAsync("", "sv", null, CancellationToken.None));
            Assert.Equal(Loc.Get("assistant.speech.embedded.node"), error.Message);
            // A failed preparation removes the old marker: the voice is not used half-installed.
            Assert.False(node.IsPrepared("sv"));
            var broken = new EmbeddedSpeech(directory, (_, _) => Bash("echo garbage"));
            Assert.Equal(Loc.Get("assistant.speech.embedded.failed"),
                (await Assert.ThrowsAsync<EmbeddedSpeechException>(() => broken.PrepareAsync("", "en", null, CancellationToken.None))).Message);
        }
        finally { Directory.Delete(directory, true); }
    }

    [LinuxFact]
    public async Task CancellingPreparationReapsItsProcess()
    {
        var directory = NewDirectory();
        var pidPath = Path.Combine(directory, "pid");
        try
        {
            const string slow = """echo $$ > "$1"; printf '%s\n' '{"type":"progress","stage":"dependencies"}'; exec sleep 600""";
            var speech = new EmbeddedSpeech(directory, (_, _) => Bash(slow, pidPath));
            using var cancel = new CancellationTokenSource();
            var task = speech.PrepareAsync("", "en", null, cancel.Token);
            while (!File.Exists(pidPath) || new FileInfo(pidPath).Length == 0) await Task.Delay(10);
            var pid = int.Parse(File.ReadAllText(pidPath));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            await WaitGone(pid);
            Assert.False(speech.IsPrepared("en"));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>The download helper keeps only files whose size and SHA-256 match (run with the real Node.js script).</summary>
    [LinuxFact]
    public async Task DownloadKeepsOnlyVerifiedFiles()
    {
        if (Launcher.WhichOnPath("node") is null) return;
        var directory = NewDirectory();
        try
        {
            new EmbeddedSpeech(directory).Extract();
            var script = Path.Combine(directory, "check.mjs");
            File.WriteAllText(script, """
                import fs from 'node:fs/promises';
                import path from 'node:path';
                import { createHash } from 'node:crypto';
                import { downloadVoice, toPcm16, verifyVoiceFiles, voiceFileProblems } from './speech-prepare.mjs';
                const good = Buffer.from('voice');
                const sha = createHash('sha256').update(good).digest('hex');
                const spec = { repo: 'a/b', revision: 'r1', files: { 'x/model.onnx': { size: good.length, sha256: sha } } };
                const cache = path.join(process.argv[2], 'models');
                const fetchOf = body => async () => new Response(body);
                const events = [];
                let failed = false;
                try { await downloadVoice(cache, spec, e => events.push(e), undefined, fetchOf('bad!!')); } catch { failed = true; }
                const target = path.join(cache, 'a', 'b', 'r1', 'x', 'model.onnx');
                const leftovers = await fs.readdir(path.dirname(target));
                await downloadVoice(cache, spec, e => events.push(e), undefined, fetchOf(good));
                const pcm = toPcm16(new Float32Array([0, 1, -1, 2, NaN]));
                const saved = (await fs.readFile(target)).toString();
                // #774: checking reports a damaged or missing file and deletes nothing; a read error is not a damaged file.
                const healthy = await voiceFileProblems(cache, spec);
                await fs.writeFile(target, 'VOICE');
                const damaged = await voiceFileProblems(cache, spec);
                let verifyFailed = false;
                try { await verifyVoiceFiles(cache, spec); } catch { verifyFailed = true; }
                const kept = (await fs.readFile(target)).toString();
                await fs.chmod(target, 0);
                let readError = false;
                try { await voiceFileProblems(cache, spec); } catch { readError = true; }
                await fs.chmod(target, 0o644);
                const stillThere = (await fs.readFile(target)).toString();
                await fs.rm(target);
                const missing = await voiceFileProblems(cache, spec);
                await downloadVoice(cache, spec, undefined, undefined, fetchOf(good));
                console.log(JSON.stringify({ failed, leftovers, saved, verifying: events.some(e => e.stage === 'verifying'), pcm: [...pcm],
                  healthy, damaged, verifyFailed, kept, readError: readError || process.getuid?.() === 0, stillThere, missing,
                  repaired: (await fs.readFile(target)).toString() }));
                """);
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = directory };
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(directory);
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, error);
            using var result = JsonDocument.Parse(output);
            var root = result.RootElement;
            Assert.True(root.GetProperty("failed").GetBoolean());
            Assert.Equal(0, root.GetProperty("leftovers").GetArrayLength());
            Assert.Equal("voice", root.GetProperty("saved").GetString());
            Assert.True(root.GetProperty("verifying").GetBoolean());
            Assert.Equal([0, 0, 255, 127, 1, 128, 255, 127, 0, 0], root.GetProperty("pcm").EnumerateArray().Select(e => e.GetInt32()));
            Assert.Equal(0, root.GetProperty("healthy").GetArrayLength());
            Assert.Equal("damaged", root.GetProperty("damaged")[0].GetProperty("state").GetString());
            Assert.True(root.GetProperty("verifyFailed").GetBoolean());
            Assert.Equal("VOICE", root.GetProperty("kept").GetString());
            Assert.True(root.GetProperty("readError").GetBoolean());
            Assert.Equal("VOICE", root.GetProperty("stillThere").GetString());
            Assert.Equal("missing", root.GetProperty("missing")[0].GetProperty("state").GetString());
            Assert.Equal("voice", root.GetProperty("repaired").GetString());
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class SyncProgress(Action<VoicePreparationProgress> report) : IProgress<VoicePreparationProgress>
    {
        public void Report(VoicePreparationProgress value) => report(value);
    }
}
