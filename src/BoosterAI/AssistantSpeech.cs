using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>NotPrepared: the embedded voice for the language has not been downloaded yet (#706).</summary>
internal enum SpeechResult { Spoken, MissingVoice, Failed, NotPrepared }

/// <summary>Local speech only. Never pass the assistant text on a command line, log it or save it to disk.</summary>
internal static class AssistantSpeech
{
    internal const int MaxVolume = 200;
    internal static int ClampVolume(int volume) => Math.Clamp(volume, 0, MaxVolume);

    /// <summary>Scale a voice's own 16-bit PCM buffer in place. Above 80% of full scale, ease boosted peaks
    /// towards the limit instead of hard clipping. Never attenuate the original when boosting.</summary>
    internal static void ApplyVolume(Span<byte> pcm, int volume)
    {
        volume = ClampVolume(volume);
        if (volume == 100) return;
        const double knee = 0.8 * short.MaxValue;
        const double headroom = short.MaxValue - knee;
        for (; pcm.Length >= 2; pcm = pcm[2..])
        {
            int sample = BinaryPrimitives.ReadInt16LittleEndian(pcm);
            double scaled = sample * volume / 100.0;
            if (volume > 100 && Math.Abs(scaled) > knee)
            {
                var excess = Math.Abs(scaled) - knee;
                var limited = knee + headroom * excess / (headroom + excess);
                scaled = Math.CopySign(Math.Max(Math.Abs(sample), limited), sample);
            }
            BinaryPrimitives.WriteInt16LittleEndian(pcm, (short)Math.Round(scaled));
        }
    }

    internal static Task<SpeechResult> SpeakAsync(string text, string language, int volume, CancellationToken cancellation, string gender = "default") =>
        Task.Run(async () =>
        {
            if (language is not ("sv" or "en") || gender is not ("default" or "male" or "female")) return SpeechResult.MissingVoice;
            if (string.IsNullOrWhiteSpace(text)) return SpeechResult.Failed;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                return await SpeakCore(text, language, gender, volume, timeout.Token);
            }
            catch (Exception)
            {
                cancellation.ThrowIfCancellationRequested();
                return SpeechResult.Failed;
            }
        }, cancellation);

    private static async Task<SpeechResult> SpeakCore(string text, string language, string gender, int volume, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(shell)) return SpeechResult.MissingVoice;
            var script = WindowsScript.Replace("LANGUAGE", language).Replace("GENDER", gender);
            var args = new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) };
            var result = await Run(Prerequisites.Hidden(shell, args), Encoding.UTF8.GetBytes(text), token);
            if (result.Code == 3) return SpeechResult.MissingVoice;
            if (result.Code != 0 || !TryReadWave(result.Output, out var pcm, out var rate)) return SpeechResult.Failed;
            return await Play(pcm, rate, volume, token);
        }

        // Both say and Piper interpret double brackets as embedded speech commands or phonemes.
        text = text.Replace('[', ' ').Replace(']', ' ');
        if (OperatingSystem.IsMacOS())
        {
            const string say = "/usr/bin/say";
            var list = await Run(Prerequisites.Hidden(say, ["-v", "?"]), [], token);
            if (list.Code != 0) return SpeechResult.Failed;
            var voice = MacVoice(Encoding.UTF8.GetString(list.Output), language, gender);
            if (voice is null) return SpeechResult.MissingVoice;
            if (volume < 100) text = FormattableString.Invariant($"[[volm {volume / 100.0:0.00}]]") + text;
            var spoken = await Run(Prerequisites.Hidden(say, ["-v", voice]), Encoding.UTF8.GetBytes(text), token);
            return spoken.Code == 0 ? SpeechResult.Spoken : SpeechResult.Failed;
        }

        var piper = Launcher.WhichOnPath("piper");
        if (piper is null) return SpeechResult.MissingVoice;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var model = PiperVoice(language, [Path.Combine(local, "piper-voices"), "/usr/share/piper-voices"], gender);
        if (model is null) return SpeechResult.MissingVoice;
        var (path, sampleRate) = model.Value;
        if (EmbeddedSpeechPlayer.LinuxPlayer(sampleRate, Launcher.WhichOnPath) is null) return SpeechResult.MissingVoice;
        var synth = Prerequisites.Hidden(piper, ["-m", path, "--output-raw"]);
        synth.Environment["PYTHONUTF8"] = "1";
        var audio = await Run(synth, Encoding.UTF8.GetBytes(text), token);
        if (audio.Code != 0) return SpeechResult.Failed;
        return await Play(audio.Output, sampleRate, volume, token);
    }

    private static async Task<SpeechResult> Play(byte[] pcm, int rate, int volume, CancellationToken token)
    {
        ApplyVolume(pcm, volume);
        return await EmbeddedSpeechPlayer.PlayAsync(pcm, rate, token) ? SpeechResult.Spoken : SpeechResult.Failed;
    }

    // OneCore and SAPI return mono PCM WAV with different sample rates and optional chunks.
    internal static bool TryReadWave(ReadOnlySpan<byte> wav, out byte[] pcm, out int rate)
    {
        pcm = [];
        rate = 0;
        if (wav.Length < 12 || !wav.StartsWith("RIFF"u8) || !wav[8..].StartsWith("WAVE"u8)) return false;
        for (var chunks = wav[12..]; chunks.Length >= 8;)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(chunks[4..]);
            if (size < 0 || size > chunks.Length - 8) return false;
            var data = chunks.Slice(8, size);
            if (chunks.StartsWith("fmt "u8))
            {
                if (size < 16 || BinaryPrimitives.ReadInt16LittleEndian(data) != 1
                    || BinaryPrimitives.ReadInt16LittleEndian(data[2..]) != 1
                    || BinaryPrimitives.ReadInt16LittleEndian(data[14..]) != 16) return false;
                rate = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
            }
            if (chunks.StartsWith("data"u8))
            {
                if (rate is < 8000 or > 96000 || size == 0 || size % 2 != 0) return false;
                pcm = data.ToArray();
                return true;
            }
            if (size == chunks.Length - 8) break;
            chunks = chunks[(8 + size + (size & 1))..];
        }
        return false;
    }

    // Words that are common in one of the two languages and rare as a word of the other (#704). Words both languages use, or
    // that are common terms in Swedish technical text ("bra", "men", "till", "vi", "by", "test", "build", "error"), are left out.
    private static readonly HashSet<string> SwedishWords = new(StringComparer.Ordinal)
    {
        "och", "att", "det", "som", "en", "ett", "den", "de", "av", "med", "om", "inte", "har", "kan", "ska", "jag", "du", "hur",
        "vad", "alla", "allt", "nu", "eller", "ingen", "inga", "inget", "ditt", "din", "dina", "sitt", "sina", "mitt",
        "sedan", "redan", "fortfarande", "eftersom", "medan", "vill", "efter", "klar", "klart", "klara", "flik", "fliken", "flikar",
        "flikarna", "svar", "fel", "arbetar", "verkar", "inom", "utan", "mot", "samt", "bara", "dem", "deras", "hos",
    };

    private static readonly HashSet<string> EnglishWords = new(StringComparer.Ordinal)
    {
        "the", "and", "is", "are", "was", "were", "to", "of", "for", "with", "on", "that", "this", "these", "those", "has", "have",
        "had", "not", "your", "you", "from", "an", "at", "or", "will", "can", "should", "would", "could", "been", "its", "there",
        "which", "still", "what", "how", "when", "where", "but", "if", "into", "about", "after", "before", "waiting", "needs",
        "need", "done", "tab", "tabs", "one", "no", "yet", "they", "their", "it's", "isn't", "doesn't", "seems", "working", "while",
    };

    // Code, paths, URLs, identifiers and numbers say nothing about the language a sentence is written in.
    private static readonly Regex Technical = new(@"`[^`]*`|\S+://\S+|\S*[/\\_=<>{}\[\]#@$|~]\S*|\S*\w\.\w\S*|\S*\d\S*|\S*\p{Ll}\p{Lu}\S*",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether <paramref name="text"/> reads as Swedish ("sv") or English ("en"), locally and without the network (#704): common
    /// function words of each language count, and so does each word with å, ä or ö for Swedish. Code, paths, URLs and identifiers
    /// are ignored. A tie, including text with no such words at all, returns <paramref name="fallback"/>.
    /// </summary>
    internal static string DetectLanguage(string text, string fallback)
    {
        int swedish = 0, english = 0;
        foreach (Match word in Regex.Matches(Technical.Replace(text, " "), @"\p{L}+(?:['’]\p{L}+)?"))
        {
            var w = word.Value.ToLowerInvariant().Replace('’', '\'');
            if (SwedishWords.Contains(w)) swedish++;
            if (w.AsSpan().IndexOfAny("åäö") >= 0) swedish++;
            if (EnglishWords.Contains(w)) english++;
        }
        return swedish > english ? "sv" : english > swedish ? "en" : fallback;
    }

    internal static string? MacVoice(string listing, string language, string gender = "default") =>
        listing.Split('\n')
            .Select(line => Regex.Match(line, @"^(.+?)\s+([a-z]{2})[-_]\w+\s+#"))
            .Where(m => m.Success && m.Groups[2].Value == language)
            .Select(m => m.Groups[1].Value.Trim())
            // say reports names and locales only. Unknown names remain available under Default.
            .Where(name => gender == "default" || gender == (name.Split(" (")[0] switch
            {
                "Alva" or "Klara" or "Samantha" or "Karen" or "Moira" or "Tessa" or "Victoria" or "Serena" => "female",
                "Oskar" or "Daniel" or "Alex" or "Tom" or "Fred" or "Oliver" or "Lee" => "male",
                _ => null,
            }))
            .OrderByDescending(name => name.Contains("(Premium)") ? 3 : name.Contains("(Enhanced)") ? 2
                : name is "Alva" or "Samantha" or "Daniel" ? 1 : 0)
            .FirstOrDefault();

    // Use the model metadata, never a guess based on a user-controlled filename.
    internal static (string Path, int Rate)? PiperVoice(string language, IEnumerable<string> directories, string gender = "default")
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
                    if (gender != "default" && (!root.TryGetProperty("gender", out var value)
                        || !string.Equals(value.GetString(), gender, StringComparison.OrdinalIgnoreCase))) continue;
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
        $gender = 'GENDER'
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        $text = [Console]::In.ReadToEnd()
        $tts = [Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType=WindowsRuntime]
        $voice = $tts::AllVoices | Where-Object { $_.Language.Split('-')[0] -eq $lang -and ($gender -eq 'default' -or $_.Gender.ToString() -eq $gender) } | Select-Object -First 1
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
            $wav.CopyTo([Console]::OpenStandardOutput())
        } else {
            Add-Type -AssemblyName System.Speech
            $synth = [System.Speech.Synthesis.SpeechSynthesizer]::new()
            $voice = $synth.GetInstalledVoices() | Where-Object {
                $_.Enabled -and $_.VoiceInfo.Culture.TwoLetterISOLanguageName -eq $lang -and
                    ($gender -eq 'default' -or $_.VoiceInfo.Gender.ToString() -eq $gender)
            } | Select-Object -First 1
            if (!$voice) { exit 3 }
            $synth.SelectVoice($voice.VoiceInfo.Name)
            $wav = [System.IO.MemoryStream]::new()
            $synth.SetOutputToWaveStream($wav)
            $synth.Speak($text)
            $synth.SetOutputToNull()
            $wav.WriteTo([Console]::OpenStandardOutput())
        }
        """;
}
