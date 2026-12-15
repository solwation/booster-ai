using System.Diagnostics;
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
            Assert.Contains("env.allowRemoteModels = download", model);
            Assert.Contains("local_files_only: !download", model);
            Assert.Contains("globalThis.fetch = () =>", model);
            Assert.Contains(LocalVoiceRuntime.Revision, model);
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
            await using var transcriber = new VoiceTranscriber(() => info);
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
        });
        var samples = Enumerable.Repeat(.1f, 16000).ToArray();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transcriber.TranscribeAsync(samples, cancel.Token));
        Assert.Equal("Final text", await transcriber.TranscribeAsync(samples, CancellationToken.None));
        Assert.Equal(2, starts);
    }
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
