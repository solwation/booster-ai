using System.Diagnostics;
using System.Text;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class VoiceAudioTests
{
    [Fact]
    public void NormalizesPcmAndSnapshotsStayIndependent()
    {
        var audio = new VoiceAudioBuffer();
        audio.Append(new short[] { short.MinValue, 0, short.MaxValue });
        var first = audio.Snapshot();
        Assert.Equal(-1, first[0]);
        Assert.Equal(0, first[1]);
        Assert.InRange(first[2], .9999f, 1f);
        Assert.InRange(audio.Level, .01, 1);
        audio.Append(new short[] { 100 });
        Assert.Equal(3, first.Length);
        Assert.Equal(4, audio.Snapshot().Length);
        audio.End();
        Assert.Equal(0, audio.Level);
    }
    [Fact]
    public void RecordingNeverExceedsTwoMinutes()
    {
        var audio = new VoiceAudioBuffer();
        audio.Append(new short[VoiceAudioBuffer.MaxSamples + 50]);
        Assert.True(audio.Full);
        audio.Append(new short[10]);
        Assert.Equal(VoiceAudioBuffer.MaxSamples, audio.Snapshot().Length);
    }
    [Fact]
    public void SilenceAndInvalidSamplesAreRejectedBeforeInference()
    {
        Assert.True(VoiceAudioBuffer.IsSilent(new float[16000]));
        Assert.True(VoiceAudioBuffer.IsSilent(Enumerable.Repeat(.0001f, 16000).ToArray()));
        Assert.False(VoiceAudioBuffer.IsSilent(Enumerable.Repeat(.1f, 16000).ToArray()));
        Assert.Throws<InvalidOperationException>(() => VoiceAudioBuffer.IsSilent(new[] { float.NaN }));
        Assert.Throws<InvalidOperationException>(() => VoiceAudioBuffer.IsSilent(new[] { 1.1f }));
    }
    [Fact]
    public async Task SilentInputDoesNotStartProcess()
    {
        await using var transcriber = new VoiceTranscriber(() => throw new Exception("must not start"));
        Assert.Equal("", await transcriber.TranscribeAsync(new float[16000], CancellationToken.None));
    }
    [Fact]
    public void SelectedDeviceIsNeverSilentlyReplaced()
    {
        VoiceInputDevice[] devices = [new("winmm:stable-b", "Same name"), new("winmm:stable-a", "Same name")];
        Assert.Equal("winmm:stable-a", VoiceAudioBuffer.Select(devices, "winmm:stable-a").Id);
        Assert.Throws<InvalidOperationException>(() => VoiceAudioBuffer.Select(devices, "winmm:removed"));
        Assert.Throws<InvalidOperationException>(() => VoiceAudioBuffer.Select(devices, ""));
    }
    [Theory]
    [InlineData("default", null)]
    [InlineData("pulse", null)]
    [InlineData("plughw:CARD=0,DEV=0", null)]
    [InlineData("plughw:CARD=USB,DEV=0", "Output")]
    public void LinuxSkipsUnstableOrOutputOnlyHints(string name, string? io) => Assert.Null(VoiceAudioLinux.ParseHint(name, "Microphone", io));
    [Fact]
    public void LinuxUsesStableCardNameAndReadableDescription()
    {
        var device = VoiceAudioLinux.ParseHint("plughw:CARD=USB,DEV=0", "USB Audio\nMicrophone", "Input");
        Assert.Equal("alsa:plughw:CARD=USB,DEV=0", device!.Id);
        Assert.Equal("USB Audio — Microphone", device.Name);
    }
    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"type\":42}")]
    [InlineData("{\"type\":\"unknown\"}")]
    [InlineData("{\"type\":\"result\",\"text\":{}}")]
    public void RejectsMalformedProtocol(string line) => Assert.Throws<InvalidOperationException>(() => VoiceTranscriberProcess.Parse(line));
    [Fact]
    public void PulseKeepsStableSourcesAndSkipsOutputMonitors()
    {
        Assert.Null(VoiceAudioPulse.ParseSource("alsa_output.usb.monitor", "Output"));
        Assert.Null(VoiceAudioPulse.ParseSource("", "Missing"));
        var device = VoiceAudioPulse.ParseSource("alsa_input.usb-microphone", "USB microphone");
        Assert.Equal("pulse:alsa_input.usb-microphone", device!.Id);
        Assert.Equal("USB microphone", device.Name);
    }
    private sealed class SyntheticCapture : VoiceAudioCapture
    {
        internal bool Released;
        protected override void Capture(string deviceId, CancellationToken cancellation)
        {
            try
            {
                Audio.Append(new short[] { 1000, -1000 });
                Started();
                cancellation.WaitHandle.WaitOne();
            }
            finally { Released = true; }
        }
    }
    [Fact]
    public async Task CaptureDisposalReleasesDeviceWithoutStoppingSnapshotsEarly()
    {
        var capture = new SyntheticCapture();
        try
        {
            await capture.StartAsync("synthetic", CancellationToken.None);
            Assert.False(capture.Released);
            Assert.Equal(2, capture.Snapshot().Length);
            Assert.False(capture.Released);
            await capture.DisposeAsync();
            Assert.True(capture.Released);
            Assert.Equal(0, capture.Level);
        }
        finally { await capture.DisposeAsync(); }
    }
    [Fact]
    public async Task CancelledStopStillReleasesCapture()
    {
        await using var capture = new SyntheticCapture();
        await capture.StartAsync("synthetic", CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture.StopAsync(new CancellationToken(true)));
        Assert.True(capture.Released);
    }
    [Fact]
    public void ReadsUnicodeTranscript() => Assert.Equal(("result", "Öppna nästa flik."), VoiceTranscriberProcess.Parse("{\"type\":\"result\",\"text\":\"Öppna nästa flik.\"}"));
    [Fact]
    public void WslLaunchPassesDistroAndPathsAsArguments()
    {
        var info = LocalVoiceRuntime.BuildStartInfo(true, "Chosen distro", "/mnt/c/Voice's folder/$(bad)", false);
        Assert.Equal("wsl.exe", info.FileName);
        Assert.Equal("Chosen distro", info.ArgumentList[1]);
        Assert.Contains("/mnt/c/Voice's folder/$(bad)", info.ArgumentList);
        Assert.DoesNotContain("$(bad)", info.ArgumentList[5]);
        Assert.True(info.CreateNoWindow);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void BuildStartInfoUsesUtf8PipesWithoutInputBom(bool windows, bool prepare)
    {
        var info = LocalVoiceRuntime.BuildStartInfo(windows, "Ubuntu", "/tmp/voice", prepare);
        Assert.Equal(Encoding.UTF8, info.StandardOutputEncoding);
        Assert.Equal(Encoding.UTF8, info.StandardErrorEncoding);
        Assert.NotNull(info.StandardInputEncoding);
        Assert.Equal(Encoding.UTF8.CodePage, info.StandardInputEncoding!.CodePage);
        Assert.Empty(info.StandardInputEncoding.GetPreamble());
    }
    [LinuxFact]
    public async Task TranscriberPreservesSwedishCharactersWithoutInputBom()
    {
        const string expected = "Å, Ä och Ö: öppna nästa flik och ändra återställningen.";
        var samples = Enumerable.Repeat(.1f, 16000).ToArray();
        // Emits raw UTF-8 JSON (like Node.js JSON.stringify in voice-supervisor.mjs) and fails if stdin starts with a UTF-8 BOM.
        const string script = """
            import json, sys
            sys.stdout.buffer.write(b'{"type":"ready"}\n')
            sys.stdout.buffer.flush()
            raw = sys.stdin.buffer.readline()
            if raw.startswith(b'\xef\xbb\xbf'):
                sys.stdout.buffer.write(b'{"type":"error"}\n')
            else:
                json.loads(raw)
                payload = ('{"type":"result","text":"' + sys.argv[1] + '"}\n').encode('utf-8')
                sys.stdout.buffer.write(payload)
            sys.stdout.buffer.flush()
            """;
        ProcessStartInfo MakeStart(Encoding? outputEncoding)
        {
            var info = new ProcessStartInfo("python3")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = outputEncoding,
            };
            info.Environment["LC_ALL"] = "C";
            info.Environment.Remove("LANG");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(script);
            info.ArgumentList.Add(expected);
            return info;
        }
        // Without UTF-8 output decoding (simulating a non-UTF-8 Windows OEM/ANSI codepage), raw UTF-8 JSON becomes mojibake.
        await using (var garbled = new VoiceTranscriber(() => MakeStart(Encoding.Latin1)))
        {
            var mojibake = await garbled.TranscribeAsync(samples, CancellationToken.None);
            Assert.NotEqual(expected, mojibake);
            Assert.Contains("Ã\u0085", mojibake, StringComparison.Ordinal);
        }
        // With VoiceTranscriber's UTF-8 pipe defaults, Swedish letters round-trip intact and stdin carries no BOM.
        await using (var transcriber = new VoiceTranscriber(() => MakeStart(null)))
        {
            Assert.Equal(expected, await transcriber.TranscribeAsync(samples, CancellationToken.None));
        }
    }
    [Fact]
    public void MissingMarkerAndInterruptedPreparationAreNotReady()
    {
        var directory = Path.Combine(Path.GetTempPath(), "booster-voice-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var runtime = new LocalVoiceRuntime(directory);
            Assert.False(runtime.IsPrepared);
            runtime.Extract();
            File.WriteAllText(Path.Combine(directory, "prepared.tmp"), "partial");
            Assert.False(runtime.IsPrepared);
            Assert.Throws<InvalidOperationException>(() => runtime.CreateTranscriber(""));
            var model = File.ReadAllText(Path.Combine(directory, "voice-model.mjs"));
            var prepare = File.ReadAllText(Path.Combine(directory, "voice-prepare.mjs"));
            Assert.Contains("env.allowRemoteModels = download", model);
            Assert.Contains("local_files_only: !download", model);
            Assert.Contains("globalThis.fetch = () =>", model);
            Assert.Contains("resolveVoiceModel", model);
            // #621, #629: long dictations are split in pauses and transcribed per segment by voice-segment.mjs,
            // not by the pipeline's fixed-stride chunks.
            var worker = File.ReadAllText(Path.Combine(directory, "voice-worker.mjs"));
            var segment = File.ReadAllText(Path.Combine(directory, "voice-segment.mjs"));
            Assert.Contains("export function speechSegments", segment);
            Assert.Contains("export async function transcribeSegments", segment);
            Assert.Contains("MAX_NEW_TOKENS = 256", segment);
            Assert.Contains("speechSegments(audio, 16000)", worker);
            Assert.Contains("transcribeSegments(audio", worker);
            Assert.DoesNotContain("chunk_length_s", worker);
            Assert.DoesNotContain("stride_length_s", worker);
            Assert.DoesNotContain("chunk_length_s", segment);
            Assert.DoesNotContain("stride_length_s", segment);
            foreach (var spec in VoiceSpeechModels.All)
            {
                Assert.Contains(spec.Repo, prepare);
                Assert.Contains(spec.Revision, prepare);
                foreach (var file in spec.Files) Assert.Contains(file.Sha256, prepare);
            }
            Assert.Contains("\"@huggingface/transformers\": \"4.3.2\"", File.ReadAllText(Path.Combine(directory, "package.json")));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
    [LinuxFact]
    public async Task NewerNvmNodeIsUsedWhenTheSystemNodeIsTooOld()
    {
        var directory = Directory.CreateTempSubdirectory("booster-voice-node-").FullName;
        Process? process = null;
        try
        {
            var old = Directory.CreateDirectory(Path.Combine(directory, "old")).FullName;
            var current = Directory.CreateDirectory(Path.Combine(directory, "current")).FullName;
            foreach (var (folder, exit) in new[] { (old, 1), (current, 0) })
            {
                var executable = Path.Combine(folder, "node");
                File.WriteAllText(executable, $"#!/bin/sh\nif [ \"$1\" = '-e' ]; then exit {exit}; fi\nprintf '%s\\n' '{{\"type\":\"ready\"}}'\n");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            File.WriteAllText(Path.Combine(directory, "nvm.sh"), "export PATH=" + Launcher.Quote(current) + ":\"$PATH\"\n");
            var start = LocalVoiceRuntime.BuildStartInfo(false, "", directory, false);
            start.Environment["PATH"] = old + ":/usr/bin:/bin";
            start.Environment["NVM_DIR"] = directory;
            process = Process.Start(start)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("{\"type\":\"ready\"}", (await output).Trim());
            Assert.Equal("", await error);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(); process.Dispose();
            }
            Directory.Delete(directory, true);
        }
    }
    [LinuxFact]
    public async Task CancellationKillsAndReapsOwnedProcess()
    {
        var directory = Path.Combine(Path.GetTempPath(), "booster-voice-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var pidPath = Path.Combine(directory, "pid");
        int pid = 0;
        try
        {
            // Deliberately ignores input EOF to exercise the bounded kill fallback.
            var info = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("echo $$ > \"$1\"; printf '%s\\n' '{\"type\":\"ready\"}'; exec sleep 60");
            info.ArgumentList.Add("fixture");
            info.ArgumentList.Add(pidPath);
            // A worker that never answers the cancel line is reaped after the grace period.
            await using var transcriber = new VoiceTranscriber(() => info, cancelGrace: TimeSpan.FromMilliseconds(200));
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transcriber.TranscribeAsync(Enumerable.Repeat(.1f, 16000).ToArray(), cancel.Token));
            pid = int.Parse(await File.ReadAllTextAsync(pidPath));
            Assert.False(Directory.Exists("/proc/" + pid));
        }
        finally
        {
            if (pid == 0 && File.Exists(pidPath)) int.TryParse(await File.ReadAllTextAsync(pidPath), out pid);
            if (pid > 0)
            {
                try { using var leftover = Process.GetProcessById(pid); if (!leftover.HasExited) { leftover.Kill(entireProcessTree: true); await leftover.WaitForExitAsync(); } }
                catch (ArgumentException) { }
            }
            Directory.Delete(directory, true);
        }
    }
    [LinuxFact]
    public async Task CancelledPreviewCanBeFollowedByFinalTranscript()
    {
        var starts = 0;
        await using var transcriber = new VoiceTranscriber(() =>
        {
            var info = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(++starts == 1
                ? "printf '%s\\n' '{\"type\":\"ready\"}'; exec sleep 60"
                : "printf '%s\\n' '{\"type\":\"ready\"}'; while IFS= read -r line; do printf '%s\\n' '{\"type\":\"result\",\"text\":\"Final text\"}'; done");
            return info;
        }, cancelGrace: TimeSpan.FromMilliseconds(200));
        var samples = Enumerable.Repeat(.1f, 16000).ToArray();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transcriber.TranscribeAsync(samples, cancel.Token));
        Assert.Equal("Final text", await transcriber.TranscribeAsync(samples, CancellationToken.None));
        Assert.Equal(2, starts);
    }
    [LinuxTheory]
    [InlineData("cancelled")]
    [InlineData("result")]
    public async Task CancelledPreviewKeepsTheWarmProcessAndThePipeInSync(string reply)
    {
        // #613: the first job answers only after the cancel line, with 'cancelled' or with a result that was already on its way.
        // Either way the reply is consumed, the caller sees a cancellation and the next job reads its own answer from the same process.
        // #642: the cancel must hit a job the worker has already read. A cancel during startup reaps the process by design, and the
        // next job would then be the first job of a fresh worker, which never answers; so the test waits for the worker's receipt marker
        // instead of assuming that bash is up within a fixed delay (which fails when the machine is loaded).
        var directory = Directory.CreateTempSubdirectory("booster-voice-cancel-").FullName;
        var received = Path.Combine(directory, "received");
        var script = """
printf '%s\n' '{"type":"ready"}'; n=0
while IFS= read -r line; do
  case "$line" in
    *'"cancel"'*) if [ "$1" = cancelled ]; then printf '%s\n' '{"type":"cancelled"}'; else printf '%s\n' '{"type":"result","text":"stale"}'; fi ;;
    *) n=$((n+1)); if [ $n -gt 1 ]; then printf '%s\n' "{\"type\":\"result\",\"text\":\"Final $n\"}"; else : > "$2"; fi ;;
  esac
done
""";
        var starts = 0;
        try
        {
            await using var transcriber = new VoiceTranscriber(() =>
            {
                starts++;
                var info = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-c", script, "fixture", reply, received }) info.ArgumentList.Add(arg);
                return info;
            }, cancelGrace: TimeSpan.FromSeconds(30));
            var samples = Enumerable.Repeat(.1f, 16000).ToArray();
            using var cancel = new CancellationTokenSource();
            var first = transcriber.TranscribeAsync(samples, cancel.Token);
            var wait = Stopwatch.StartNew();
            while (!File.Exists(received))
            {
                Assert.False(first.IsCompleted, "the first job must stay pending until it is cancelled");
                Assert.True(wait.Elapsed < TimeSpan.FromSeconds(60), "the worker never received the first job");
                await Task.Delay(10);
            }
            var watch = Stopwatch.StartNew();
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "the cancel line must be answered, not the grace period awaited");
            Assert.Equal("Final 2", await transcriber.TranscribeAsync(samples, CancellationToken.None));
            Assert.Equal(1, starts);
        }
        finally { Directory.Delete(directory, true); }
    }
    [Fact]
    public void CancelledReplyIsAValidWorkerMessage() =>
        Assert.Equal(("cancelled", ""), VoiceTranscriberProcess.Parse("{\"type\":\"cancelled\"}"));
    [LinuxFact]
    public async Task ReusesOneProcessForSerialPreviews()
    {
        var info = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("printf '%s\\n' '{\"type\":\"ready\"}'; while IFS= read -r line; do printf '%s\\n' '{\"type\":\"result\",\"text\":\"Hej\"}'; done");
        var starts = 0;
        await using var transcriber = new VoiceTranscriber(() => { starts++; return info; });
        await Task.WhenAll(transcriber.WarmAsync(CancellationToken.None), transcriber.WarmAsync(CancellationToken.None));
        Assert.Equal(1, starts);
        var samples = Enumerable.Repeat(.1f, 16000).ToArray();
        var results = await Task.WhenAll(transcriber.TranscribeAsync(samples, CancellationToken.None), transcriber.TranscribeAsync(samples, CancellationToken.None));
        Assert.All(results, text => Assert.Equal("Hej", text));
        Assert.Equal(1, starts);
    }
    [Fact]
    public async Task UnpreparedRuntimeWarmupDoesNotExtractDownloadOrStartAProcess()
    {
        var directory = Path.Combine(Path.GetTempPath(), "booster-voice-unprepared-" + Guid.NewGuid().ToString("N"));
        var runtime = new LocalVoiceRuntime(directory, _ => throw new Exception("must not start"));
        try
        {
            await runtime.ConfigureWarmupAsync("test", true);
            Assert.False(Directory.Exists(directory)); Assert.False(runtime.IsPrepared);
        }
        finally { await runtime.StopWarmupAsync(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
    [LinuxFact]
    public async Task ProcessThatDiesAfterWarmupIsRecreatedForTheFirstRecording()
    {
        var starts = 0;
        await using var transcriber = new VoiceTranscriber(() =>
        {
            var info = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(++starts == 1
                ? "printf '%s\\n' '{\"type\":\"ready\"}'; exit 0"
                : "printf '%s\\n' '{\"type\":\"ready\"}'; while IFS= read -r line; do printf '%s\\n' '{\"type\":\"result\",\"text\":\"Recovered\"}'; done");
            return info;
        });
        await transcriber.WarmAsync(default);
        // The first short-lived shell has no child; let its exit notification reach Process.
        await Task.Delay(100);
        Assert.Equal("Recovered", await transcriber.TranscribeAsync(Enumerable.Repeat(.1f, 16000).ToArray(), default));
        Assert.Equal(2, starts);
    }

}
