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

    // A plain language means at least one voice. Qualified entries require a known match.
    internal static IReadOnlySet<string> ParseWindows(string output)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var fields = line.Trim().Split(':');
            if (fields.Length < 2 || fields[0] != "voice") continue;
            var language = fields[1].Split('-', '_')[0].Trim().ToLowerInvariant();
            if (!Regex.IsMatch(language, "^[a-z]{2,3}$")) continue;
            found.Add(language);
            if (fields.Length == 3 && fields[2].ToLowerInvariant() is "male" or "female")
                found.Add(language + ":" + fields[2].ToLowerInvariant());
        }
        return found;
    }

    private static IReadOnlySet<string> Inventory(Func<string, string, bool> available)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var language in new[] { "sv", "en" })
            foreach (var gender in new[] { "default", "male", "female" })
                if (available(language, gender)) found.Add(gender == "default" ? language : language + ":" + gender);
        return found;
    }

    /// <summary>The languages of <c>say -v ?</c>, read the way <see cref="AssistantSpeech.MacVoice"/> picks a voice.</summary>
    internal static IReadOnlySet<string> MacLanguages(string listing) =>
        Inventory((language, gender) => AssistantSpeech.MacVoice(listing, language, gender) is not null);

    /// <summary>Piper and a player on PATH, and a voice whose metadata names the language (<see cref="AssistantSpeech.PiperVoice"/>).</summary>
    internal static IReadOnlySet<string> LinuxLanguages(bool piper, bool player, IEnumerable<string> directories)
    {
        if (!piper || !player) return new HashSet<string>(StringComparer.Ordinal);
        var list = directories.ToList();
        return Inventory((language, gender) => AssistantSpeech.PiperVoice(language, list, gender) is not null);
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
            $languages += @($tts::AllVoices | ForEach-Object { $_.Language + ':' + $_.Gender.ToString() })
        } catch { }
        try {
            Add-Type -AssemblyName System.Speech
            $synth = [System.Speech.Synthesis.SpeechSynthesizer]::new()
            $languages += @($synth.GetInstalledVoices() | Where-Object { $_.Enabled } | ForEach-Object { $_.VoiceInfo.Culture.Name + ':' + $_.VoiceInfo.Gender.ToString() })
            $synth.Dispose()
        } catch { }
        $languages | ForEach-Object { 'voice:' + $_ }
        """;
}
