using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoosterAI;

internal enum SpeechResult { Spoken, MissingVoice, Failed }

/// <summary>Local speech only. Never pass the assistant text on a command line, log it or save it to disk.</summary>
internal static class AssistantSpeech
{
    internal static Task<SpeechResult> SpeakAsync(string text, string language, CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            if (language is not ("sv" or "en")) return SpeechResult.MissingVoice;
            if (string.IsNullOrWhiteSpace(text)) return SpeechResult.Failed;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                return await SpeakCore(text, language, timeout.Token);
            }
            catch (Exception)
            {
                cancellation.ThrowIfCancellationRequested();
                return SpeechResult.Failed;
            }
        }, cancellation);

    private static async Task<SpeechResult> SpeakCore(string text, string language, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(shell)) return SpeechResult.MissingVoice;
            var script = WindowsScript.Replace("LANGUAGE", language);
            var args = new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) };
            var result = await Run(Prerequisites.Hidden(shell, args), Encoding.UTF8.GetBytes(text), token);
            return result.Code switch { 0 => SpeechResult.Spoken, 3 => SpeechResult.MissingVoice, _ => SpeechResult.Failed };
        }

        // Both say and Piper interpret double brackets as embedded speech commands or phonemes.
        var input = Encoding.UTF8.GetBytes(text.Replace('[', ' ').Replace(']', ' '));
        if (OperatingSystem.IsMacOS())
        {
            const string say = "/usr/bin/say";
            var list = await Run(Prerequisites.Hidden(say, ["-v", "?"]), [], token);
            if (list.Code != 0) return SpeechResult.Failed;
            var voice = MacVoice(Encoding.UTF8.GetString(list.Output), language);
            if (voice is null) return SpeechResult.MissingVoice;
            var spoken = await Run(Prerequisites.Hidden(say, ["-v", voice]), input, token);
            return spoken.Code == 0 ? SpeechResult.Spoken : SpeechResult.Failed;
        }

        var piper = Launcher.WhichOnPath("piper");
        var pulse = Launcher.WhichOnPath("paplay");
        var player = pulse ?? Launcher.WhichOnPath("aplay");
        if (piper is null || player is null) return SpeechResult.MissingVoice;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var model = PiperVoice(language, [Path.Combine(local, "piper-voices"), "/usr/share/piper-voices"]);
        if (model is null) return SpeechResult.MissingVoice;
        var (path, rate) = model.Value;
        var synth = Prerequisites.Hidden(piper, ["-m", path, "--output-raw"]);
        synth.Environment["PYTHONUTF8"] = "1";
        var pcm = await Run(synth, input, token);
        if (pcm.Code != 0 || pcm.Output.Length == 0) return SpeechResult.Failed;
        var play = Prerequisites.Hidden(player, pulse is not null
            ? ["--raw", "--format=s16le", "--channels=1", $"--rate={rate}"]
            : ["-t", "raw", "-f", "S16_LE", "-c", "1", "-r", rate.ToString()]);
        var playback = await Run(play, pcm.Output, token);
        return playback.Code == 0 ? SpeechResult.Spoken : SpeechResult.Failed;
    }

    internal static string? MacVoice(string listing, string language) =>
        listing.Split('\n')
            .Select(line => Regex.Match(line, @"^(.+?)\s+([a-z]{2})[-_]\w+\s+#"))
            .Where(m => m.Success && m.Groups[2].Value == language)
            .Select(m => m.Groups[1].Value.Trim())
            .OrderByDescending(name => name.Contains("(Premium)") ? 3 : name.Contains("(Enhanced)") ? 2
                : name is "Alva" or "Samantha" or "Daniel" ? 1 : 0)
            .FirstOrDefault();

    // Use the model metadata, never a guess based on a user-controlled filename.
    internal static (string Path, int Rate)? PiperVoice(string language, IEnumerable<string> directories)
    {
        foreach (var dir in directories.Where(Path.IsPathFullyQualified).Where(Directory.Exists))
        {
            foreach (var path in Directory.EnumerateFiles(dir, "*.onnx").Order(StringComparer.Ordinal))
            {
                try
                {
                    using var config = JsonDocument.Parse(File.ReadAllBytes(path + ".json"));
                    var root = config.RootElement;
                    var code = root.GetProperty("language").GetProperty("code").GetString();
                    var rate = root.GetProperty("audio").GetProperty("sample_rate").GetInt32();
                    if (code?.Split('_', '-')[0] == language && rate is >= 8000 and <= 96000)
                        return (path, rate);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                    or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    // A broken or half-installed voice must not hide another usable voice.
                }
            }
        }
        return null;
    }

    internal static async Task<(int Code, byte[] Output)> Run(ProcessStartInfo start, byte[] input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start)!;
        try
        {
            // App shutdown may finish before an async continuation gets scheduled.
            using var stop = token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { } // Already exited.
                catch (System.ComponentModel.Win32Exception) { } // Retry during cleanup.
            });
            using var output = new MemoryStream();
            var read = process.StandardOutput.BaseStream.CopyToAsync(output, token);
            var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.BaseStream.WriteAsync(input, token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            await Task.WhenAll(read, discard);
            token.ThrowIfCancellationRequested();
            return (process.ExitCode, output.ToArray());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    // OneCore and desktop SAPI can expose different installed languages on the same machine.
    private const string WindowsScript = """
        $ErrorActionPreference = 'Stop'
        $lang = 'LANGUAGE'
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        $text = [Console]::In.ReadToEnd()
        $tts = [Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType=WindowsRuntime]
        $voice = $tts::AllVoices | Where-Object { $_.Language.Split('-')[0] -eq $lang } | Select-Object -First 1
        if ($voice) {
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $synth = $tts::new()
            $synth.Voice = $voice
            $async = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
                $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetGenericArguments().Count -eq 1
            } | Select-Object -First 1
            $op = $synth.SynthesizeTextToStreamAsync($text)
            $stream = $async.MakeGenericMethod([Windows.Media.SpeechSynthesis.SpeechSynthesisStream]).Invoke($null,@($op)).Result
            $wav = [System.IO.WindowsRuntimeStreamExtensions]::AsStreamForRead($stream)
            [System.Media.SoundPlayer]::new($wav).PlaySync()
        } else {
            Add-Type -AssemblyName System.Speech
            $synth = [System.Speech.Synthesis.SpeechSynthesizer]::new()
            $voice = $synth.GetInstalledVoices() | Where-Object {
                $_.Enabled -and $_.VoiceInfo.Culture.TwoLetterISOLanguageName -eq $lang
            } | Select-Object -First 1
            if (!$voice) { exit 3 }
            $synth.SelectVoice($voice.VoiceInfo.Name)
            $synth.Speak($text)
        }
        """;
}
