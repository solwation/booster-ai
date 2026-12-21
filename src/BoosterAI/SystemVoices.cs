using System.Text;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// Which languages the operating system's own voices cover (#705), for the voice source System voices. Only the inventory is read:
/// nothing is spoken, downloaded or installed, and on Windows the check runs PowerShell hidden, like <see cref="AssistantSpeech"/>.
/// </summary>
internal static class SystemVoices
{
    /// <summary>Windows' speech settings, where Time &amp; language → Speech → Add voices installs a voice.</summary>
    internal const string WindowsSpeechSettings = "ms-settings:speech";

    /// <summary>
    /// The two-letter languages with at least one usable system voice, or null when the check itself failed (PowerShell or
    /// <c>say</c> missing or failing, or the timeout). Runs on the thread pool; never on the UI thread.
    /// </summary>
    internal static Task<IReadOnlySet<string>?> ListLanguagesAsync(CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                return await ListCore(timeout.Token);
            }
            catch (Exception) when (!cancellation.IsCancellationRequested)
            {
                return null;
            }
        }, cancellation);

    private static async Task<IReadOnlySet<string>?> ListCore(CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(shell)) return null;
            var args = new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsScript)) };
            var result = await AssistantSpeech.Run(Prerequisites.Hidden(shell, args), [], token);
            return result.Code == 0 ? ParseWindows(Encoding.UTF8.GetString(result.Output)) : null;
        }
        if (OperatingSystem.IsMacOS())
        {
            var list = await AssistantSpeech.Run(Prerequisites.Hidden("/usr/bin/say", ["-v", "?"]), [], token);
            return list.Code == 0 ? MacLanguages(Encoding.UTF8.GetString(list.Output)) : null;
        }
        // Linux: the same lookup the speech itself does, so the status never promises a voice that cannot play.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return LinuxLanguages(Launcher.WhichOnPath("piper") is not null,
            (Launcher.WhichOnPath("paplay") ?? Launcher.WhichOnPath("aplay")) is not null,
            [Path.Combine(local, "piper-voices"), "/usr/share/piper-voices"]);
    }

    /// <summary>The Windows script's "voice:&lt;culture&gt;" lines (OneCore and enabled SAPI voices) as two-letter languages.</summary>
    internal static IReadOnlySet<string> ParseWindows(string output) =>
        output.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("voice:", StringComparison.Ordinal))
            .Select(line => line["voice:".Length..].Split('-', '_')[0].Trim().ToLowerInvariant())
            .Where(code => Regex.IsMatch(code, "^[a-z]{2,3}$"))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The languages of <c>say -v ?</c>, read the way <see cref="AssistantSpeech.MacVoice"/> picks a voice.</summary>
    internal static IReadOnlySet<string> MacLanguages(string listing) =>
        new[] { "sv", "en" }.Where(language => AssistantSpeech.MacVoice(listing, language) is not null).ToHashSet(StringComparer.Ordinal);

    /// <summary>Piper and a player on PATH, and a voice whose metadata names the language (<see cref="AssistantSpeech.PiperVoice"/>).</summary>
    internal static IReadOnlySet<string> LinuxLanguages(bool piper, bool player, IEnumerable<string> directories)
    {
        if (!piper || !player) return new HashSet<string>(StringComparer.Ordinal);
        var list = directories.ToList();
        return new[] { "sv", "en" }.Where(language => AssistantSpeech.PiperVoice(language, list) is not null).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The platform whose install path Settings and the notice show; screenshots set another (--fake-voice-os).</summary>
    internal static bool ShowWindows { get; set; } = OperatingSystem.IsWindows();
    internal static bool ShowMac { get; set; } = OperatingSystem.IsMacOS();
    internal static string HelpKey() => HelpKey(ShowWindows, ShowMac);

    /// <summary>The short install instruction for a platform: Windows, macOS or Linux.</summary>
    internal static string HelpKey(bool windows, bool mac) =>
        windows ? "assistant.speech.system.help.windows" : mac ? "assistant.speech.system.help.mac" : "assistant.speech.system.help.linux";

    // The same two inventories AssistantSpeech reads aloud with: OneCore (WinRT) and enabled desktop SAPI voices.
    private const string WindowsScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $languages = @()
        try {
            $tts = [Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType=WindowsRuntime]
            $languages += @($tts::AllVoices | ForEach-Object { $_.Language })
        } catch { }
        try {
            Add-Type -AssemblyName System.Speech
            $synth = [System.Speech.Synthesis.SpeechSynthesizer]::new()
            $languages += @($synth.GetInstalledVoices() | Where-Object { $_.Enabled } | ForEach-Object { $_.VoiceInfo.Culture.Name })
            $synth.Dispose()
        } catch { }
        $languages | ForEach-Object { 'voice:' + $_ }
        """;
}
