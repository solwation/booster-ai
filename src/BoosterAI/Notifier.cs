using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;

namespace BoosterAI;

/// <summary>
/// System notifications without extra dependencies: a Windows toast through Windows PowerShell's
/// WinRT access (hidden, no console window), notify-send on Linux when it is installed, or <c>osascript</c>
/// (<c>display notification</c>) on macOS (#637).
/// Clicking a notification shows the main window: on Windows the toast launches the <c>boosterai:</c>
/// protocol, whose new process hands the request to the running GUI through <see cref="SingleInstance"/>;
/// on Linux a notify-send with actions reports the click back to this process. On macOS a notification from
/// osascript has no click action of its own; when the optional <c>terminal-notifier</c> is installed it is used
/// instead and a click activates BoosterAI by its bundle id (the window comes forward, but not a particular tab or question).
/// </summary>
public static class Notifier
{
    /// <summary>The AppUserModelID the toast is shown under; registered in HKCU on first use.</summary>
    public const string AppId = "BoosterAI.App";

    /// <summary>The URL scheme a toast click launches; registered in HKCU next to the AppUserModelID.</summary>
    public const string Protocol = "boosterai";

    /// <summary>The argument a toast click starts BoosterAI with; any GUI launch activates the running window.</summary>
    public const string ShowUri = Protocol + ":show";

    /// <summary>A status channel notification's click (#249): shows the main window with the agent's open question.</summary>
    public const string QuestionUri = Protocol + ":question";

    private const string QuestionToastGroup = "Questions";
    /// <summary>The bundle identifier in <c>tools/macos/Info.plist</c>; terminal-notifier activates the app by it on a click (#637).</summary>
    public const string MacBundleId = "io.github.solwation.boosterai";

    private const string LoadToastManager = "[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] > $null";
    private static string? _linuxNotifyHelp;
    private static bool? _linuxNotifySend;
    private static bool LinuxNotifySend => _linuxNotifySend ??= Launcher.OnPath("notify-send");
    private static string LinuxNotifyHelp => _linuxNotifyHelp ??= ReadLinuxNotifyHelp();

    /// <summary>
    /// Where <see cref="Show(string, string, bool)"/> sends a notification; the system notification by default.
    /// Tests replace it with a recording fake, so a test run never writes the user's HKCU registration and never
    /// shows a real toast (#269: a Windows test run once pointed the boosterai: protocol at testhost.exe).
    /// </summary>
    internal static Action<string, string, bool> Post { get; set; } = (title, body, openQuestion) => ShowOnSystem(title, body, openQuestion);

    public static void Show(string title, string body) => Show(title, body, openQuestion: false);

    private static readonly object QueueLock = new();
    private static Task _queueTail = Task.CompletedTask;

    /// <summary>
    /// Queues the notification and returns at once (#499): process starts and the registry writes behind a toast
    /// must not run on the UI thread. One chained background task delivers them one by one, so the order is kept.
    /// </summary>
    /// <param name="openQuestion">A click opens the open question of the tab that asked (#249), not only the window.</param>
    public static void Show(string title, string body, bool openQuestion)
    {
        lock (QueueLock)
        {
            _queueTail = _queueTail.ContinueWith(_ =>
            {
                try { Post(title, body, openQuestion); }
                catch (Exception)
                {
                    // A notification is a courtesy; the status column still shows what happened.
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>Waits until every notification queued so far has been delivered; tests use it to see the effect of <see cref="Show(string, string, bool)"/>.</summary>
    internal static bool WaitIdle(TimeSpan? timeout = null)
    {
        Task tail;
        lock (QueueLock) tail = _queueTail;
        return tail.Wait(timeout ?? TimeSpan.FromSeconds(30));
    }

    private static readonly object RegisterLock = new();
    private static bool? _registered;

    /// <summary>The registry writes; replaced by tests that count calls.</summary>
    internal static Func<bool> RegisterWrite { get; set; } = Register;

    /// <summary>Registers once per run (#499); later toasts reuse the outcome instead of writing the registry again.</summary>
    internal static bool EnsureRegistered()
    {
        lock (RegisterLock) return _registered ??= RegisterWrite();
    }

    /// <summary>The real toast or notify-send; false when this process is not BoosterAI itself and nothing is shown.</summary>
    internal static bool ShowOnSystem(string title, string body, bool openQuestion)
    {
        // Only BoosterAI shows notifications: a test host or another tool that reaches this code neither toasts nor registers.
        if (!IsAppProcess(Environment.ProcessPath, EntryAssemblyPath())) return false;
        if (OperatingSystem.IsWindows())
        {
            EnsureRegistered();
            Run("powershell.exe", ToastArgs(title, body, openQuestion));
            return true;
        }
        if (OperatingSystem.IsMacOS()) return ShowOnMac(title, body);
        if (!LinuxNotifySend) return false;
        if (LinuxNotifyHelp.Contains("--action", StringComparison.Ordinal)) ShowLinuxClickable(title, body, openQuestion);
        else Run("notify-send", ["-a", "BoosterAI", title, body]);
        return true;
    }

    /// <summary>
    /// The macOS notification (#637): terminal-notifier when installed (its click activates BoosterAI), else osascript, which
    /// shows the banner without taking focus but has no click action. False when neither tool exists.
    /// </summary>
    private static bool ShowOnMac(string title, string body)
    {
        if (MacTool("terminal-notifier") is { } notifier) Run(notifier, MacTerminalNotifierArgs(title, body));
        else if (MacTool("osascript") is { } osascript) Run(osascript, MacNotificationArgs(title, body));
        else return false;
        return true;
    }

    /// <summary>
    /// The osascript arguments for <c>display notification</c>. Title and body travel as script arguments (<c>argv</c>), so
    /// quotes, backslashes and newlines in them need no escaping and cannot become AppleScript code.
    /// </summary>
    public static string[] MacNotificationArgs(string title, string body) =>
    [
        "-e", "on run argv",
        "-e", "display notification (item 2 of argv) with title (item 1 of argv)",
        "-e", "end run",
        "--", title, body,
    ];

    /// <summary>The terminal-notifier arguments: the group replaces an earlier BoosterAI banner of the same kind, a click activates the app.</summary>
    public static string[] MacTerminalNotifierArgs(string title, string body) =>
        ["-title", title, "-message", body, "-group", MacBundleId, "-activate", MacBundleId];

    /// <summary>
    /// The full path of a macOS tool, or null. A GUI app inherits only a minimal PATH (no Homebrew), so the usual
    /// Homebrew directories are searched too.
    /// </summary>
    internal static string? MacTool(string name) =>
        MacToolDirs(Environment.GetEnvironmentVariable("PATH")).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    internal static IEnumerable<string> MacToolDirs(string? path) =>
        (path ?? "").Split(':').Concat(["/usr/bin", "/opt/homebrew/bin", "/usr/local/bin"]).Where(d => d != "").Distinct();

    /// <summary>The powershell.exe arguments that show the toast (the script is passed encoded).</summary>
    public static string[] ToastArgs(string title, string body, bool openQuestion = false) =>
        ToastCommand(ToastScript(title, body, openQuestion));

    private static string[] ToastCommand(string script) =>
        ["-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script))];

    public static string ToastScript(string title, string body, bool openQuestion = false) =>
        ToastScript(title, body, openQuestion, tag: null);

    internal static string ToastScript(string title, string body, bool openQuestion, string? tag)
    {
        var xml = $"<toast activationType=\"protocol\" launch=\"{(openQuestion ? QuestionUri : ShowUri)}\"><visual><binding template=\"ToastGeneric\"><text>{SecurityElement.Escape(title)}</text>" +
                  $"<text>{SecurityElement.Escape(body)}</text></binding></visual></toast>";
        var lines = new List<string>
        {
            LoadToastManager,
            "[Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] > $null",
            "$x = New-Object Windows.Data.Xml.Dom.XmlDocument",
            $"$x.LoadXml('{xml.Replace("'", "''")}')",
            "$toast = [Windows.UI.Notifications.ToastNotification]::new($x)",
        };
        if (tag is not null)
        {
            lines.Add($"$toast.Tag = '{EscapeLiteral(tag)}'");
            lines.Add($"$toast.Group = '{QuestionToastGroup}'");
        }
        lines.Add($"[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('{AppId}').Show($toast)");
        return string.Join('\n', lines);
    }

    internal static string DismissToastScript(string tag) => LoadToastManager + "\n"
        + $"[Windows.UI.Notifications.ToastNotificationManager]::History.Remove('{EscapeLiteral(tag)}', '{QuestionToastGroup}', '{AppId}')";

    private static string EscapeLiteral(string text) => text.Replace("'", "''");

    /// <summary>Shows a question and returns a callback to remove its system notification when the question closes.</summary>
    internal static Action? ShowQuestion(string title, string body)
    {
        if (!IsAppProcess(Environment.ProcessPath, EntryAssemblyPath())) return null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                EnsureRegistered();
                var tag = Guid.NewGuid().ToString("N")[..16];
                var shown = RunAndWait("powershell.exe", ToastCommand(ToastScript(title, body, openQuestion: true, tag)));
                return () => _ = DismissWindowsQuestion(shown, tag);
            }
            if (LinuxNotifySend && Launcher.OnPath("gdbus") && Launcher.OnPath("stdbuf")
                && LinuxNotifyHelp.Contains("--action", StringComparison.Ordinal)
                && LinuxNotifyHelp.Contains("--print-id", StringComparison.Ordinal))
                return ShowLinuxQuestion(title, body);
            Show(title, body, openQuestion: true);
        }
        catch (Exception) { }
        return null;
    }

    private static async Task DismissWindowsQuestion(Task shown, string tag)
    {
        await shown;
        await RunAndWait("powershell.exe", ToastCommand(DismissToastScript(tag)));
    }

    private static Action? ShowLinuxQuestion(string title, string body)
    {
        // Some libnotify versions buffer their printed id until exit when stdout is a pipe.
        var psi = new ProcessStartInfo("stdbuf") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-oL", "notify-send", "--print-id" }.Concat(LinuxClickableArgs(title, body))) psi.ArgumentList.Add(arg);
        var process = Process.Start(psi);
        if (process is null) return null;
        var id = new TaskCompletionSource<uint?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dismissed = 0;
        _ = Task.Run(async () =>
        {
            using (process)
            {
                try
                {
                    var first = await process.StandardOutput.ReadLineAsync();
                    id.TrySetResult(uint.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null);
                    var action = await process.StandardOutput.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    if (action.Trim() == "default" && Volatile.Read(ref dismissed) == 0) Program.Instance?.RequestActivation(true);
                }
                catch (Exception) { }
                finally { id.TrySetResult(null); }
            }
        });
        return () =>
        {
            if (Interlocked.Exchange(ref dismissed, 1) == 0) _ = DismissLinuxQuestion(id.Task, process);
        };
    }

    internal static string[] CloseLinuxNotificationArgs(uint id) =>
        ["call", "--session", "--timeout", "2", "--dest", "org.freedesktop.Notifications", "--object-path",
            "/org/freedesktop/Notifications", "--method", "org.freedesktop.Notifications.CloseNotification",
            id.ToString(CultureInfo.InvariantCulture)];

    private static async Task DismissLinuxQuestion(Task<uint?> notification, Process process)
    {
        try
        {
            if (await notification.WaitAsync(TimeSpan.FromSeconds(5)) is { } id)
                await RunAndWait("gdbus", CloseLinuxNotificationArgs(id));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            // The desktop may have stopped responding. Release the wait helper in that case.
            try { process.Kill(entireProcessTree: true); }
            catch (Exception) { }
        }
        catch (InvalidOperationException) { } // The reader already disposed the exited process.
    }

    private static async Task RunAndWait(string executable, IEnumerable<string> args)
    {
        try
        {
            using var process = Start(executable, args);
            if (process is null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); }
        }
        catch (Exception) { }
    }

    /// <summary>
    /// An unpackaged app needs its AppUserModelID registered for toasts to show its name and icon, and the
    /// <c>boosterai:</c> protocol registered for a click to start BoosterAI. Writes nothing (false) unless
    /// <see cref="RegistrationCommand"/> accepts this process; the decision is documented there.
    /// </summary>
    internal static bool Register()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (RegistrationCommand(Environment.ProcessPath, EntryAssemblyPath(), InstalledExe(), File.Exists) is not { } command) return false;
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\AppUserModelId\" + LegacyNames.OldAppId, throwOnMissingSubKey: false);
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
        key.SetValue("DisplayName", "BoosterAI");
        var icon = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoosterAI", "boosterai.png");
        LegacyNames.RemoveOldLocalData(LegacyNames.OldLocalAppDir);
        if (!File.Exists(icon))
        {
            using var src = Avalonia.Platform.AssetLoader.Open(new Uri("avares://BoosterAI/Assets/boosterai.png"));
            Directory.CreateDirectory(Path.GetDirectoryName(icon)!);
            using var dst = File.Create(icon);
            src.CopyTo(dst);
        }
        key.SetValue("IconUri", icon);
        using var proto = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Protocol);
        proto.SetValue("", "URL:BoosterAI");
        proto.SetValue("URL Protocol", "");
        using var open = proto.CreateSubKey(@"shell\open\command");
        if (open.GetValue("") as string != command) open.SetValue("", command);
        return true;
    }

    /// <summary>
    /// The protocol command to register, or null to leave the registry alone. The decision (#269):
    /// only a real BoosterAI run registers (<see cref="IsAppProcess"/>), never testhost, a setup copy
    /// (BoosterAI-Setup*.exe) or another tool that reaches this code. The installed copy takes precedence when
    /// it exists, also over a development or portable build: a build folder can be cleaned or moved, and any copy
    /// hands the click to the running GUI through <see cref="SingleInstance"/>, so the installed one reaches a
    /// running development build as well. Without an installed copy this copy is registered.
    /// </summary>
    public static string? RegistrationCommand(string? processPath, string? entryAssembly, string? installedExe, Func<string, bool> exists)
    {
        if (!IsAppProcess(processPath, entryAssembly)) return null;
        if (!string.IsNullOrEmpty(installedExe) && exists(installedExe)) return LaunchCommand(installedExe);
        return LaunchCommand(processPath, entryAssembly);
    }

    /// <summary>True for BoosterAI(.exe) itself or <c>dotnet BoosterAI.dll</c>; false for any other host or name.</summary>
    public static bool IsAppProcess(string? processPath, string? entryAssembly)
    {
        var exe = FileName(processPath);
        if (exe.Equals("dotnet", StringComparison.OrdinalIgnoreCase) || exe.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return FileName(entryAssembly).Equals(Installer.AppName + ".dll", StringComparison.OrdinalIgnoreCase);
        return exe.Equals(Installer.AppName, StringComparison.OrdinalIgnoreCase) || exe.Equals(Installer.AppName + ".exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the start arguments carry the click that asks for the open question (#249); a trailing slash is tolerated.</summary>
    public static bool IsQuestionLaunch(IEnumerable<string> args) =>
        args.Any(a => a.TrimEnd('/').Equals(QuestionUri, StringComparison.OrdinalIgnoreCase));

    private static string FileName(string? path) => string.IsNullOrEmpty(path) ? "" : path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string? EntryAssemblyPath()
    {
        var name = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        if (string.IsNullOrEmpty(name)) return null;
        var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
        return File.Exists(path) ? path : null;
    }

    private static string? InstalledExe()
    {
        try { return Installer.CurrentPlan().Exe; }
        catch (Exception) { return null; }
    }

    /// <summary>The protocol's open command for this copy of BoosterAI, or null when the executable is unknown.</summary>
    public static string? LaunchCommand(string? processPath = null, string? entryAssembly = null)
    {
        processPath ??= Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath)) return null;
        // Under `dotnet BoosterAI.dll` the process is the host; the click must start the app, not bare dotnet.
        var exe = processPath[(processPath.LastIndexOfAny(['/', '\\']) + 1)..];
        if (exe.Equals("dotnet", StringComparison.OrdinalIgnoreCase) || exe.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            entryAssembly ??= EntryAssemblyPath();
            return string.IsNullOrEmpty(entryAssembly) ? null : $"\"{processPath}\" \"{entryAssembly}\" \"%1\"";
        }
        return $"\"{processPath}\" \"%1\"";
    }

    /// <summary>The notify-send arguments whose default action (a click on the notification) is printed on exit.</summary>
    public static string[] LinuxClickableArgs(string title, string body) =>
        ["-a", "BoosterAI", "--action=default=" + Loc.Get("tray.show"), "--wait", title, body];

    /// <summary>libnotify 0.7.9 and later; older notify-send rejects --action and shows nothing.</summary>
    private static string ReadLinuxNotifyHelp()
    {
        try
        {
            var psi = new ProcessStartInfo("notify-send", "--help") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p is null) return "";
            var help = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(2000);
            return help;
        }
        catch (Exception) { return ""; }
    }

    private static void ShowLinuxClickable(string title, string body, bool openQuestion)
    {
        var psi = new ProcessStartInfo("notify-send") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in LinuxClickableArgs(title, body)) psi.ArgumentList.Add(a);
        var p = Process.Start(psi);
        if (p is null) return;
        // --wait keeps notify-send alive until the notification closes; it prints the chosen action, if any.
        _ = Task.Run(async () =>
        {
            using (p)
            {
                try
                {
                    var action = await p.StandardOutput.ReadToEndAsync();
                    await p.WaitForExitAsync();
                    if (action.Trim() == "default") Program.Instance?.RequestActivation(openQuestion);
                }
                catch (Exception) { }
            }
        });
    }

    private static void Run(string exe, IEnumerable<string> args) => Start(exe, args)?.Dispose();

    private static Process? Start(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi);
    }
}
