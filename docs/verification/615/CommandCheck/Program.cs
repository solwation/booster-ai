using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BoosterAI;

if (!OperatingSystem.IsWindows()) return 0;
var output = args[0];
var terminal = args[1];
var token = "BoosterAI615-" + Guid.NewGuid().ToString("N");
var marker = "/tmp/" + token;
var foreground = Native.GetForegroundWindow();
var desktop = Native.CreateDesktop(token, null, 0, 0, 0x1FF, 0);
if (desktop == 0) throw new System.ComponentModel.Win32Exception();
Process? process = null;
nint hwnd = 0;
var focusUnchanged = true;
string? markerText = null;
var titles = new List<string>();
var sessionRoot = Path.Combine(Path.GetTempPath(), token);
// #615: a Standard claude tab must start as `CLAUDE_CODE_EFFORT_LEVEL=auto claude --model default`; a real tracked script in
// Windows Terminal on a private desktop, with a neutral fake claude first on PATH that records its arguments and the variable.
var session = new TabSession(sessionRoot, DateTime.Now);
var track = session.NewTrack(logo: false, statusChannel: false) ?? throw new Exception("No track");
var cli = Launcher.TabScript(new TabConfig { Name = token, Directory = "/tmp", Llm = "claude" }, track: track);
var bin = "/tmp/" + token + "-bin";
var fake = string.Join("\n",
    "#!/bin/bash",
    "printf '%s|%s|%s|%s' \"$CLAUDE_CODE_EFFORT_LEVEL\" \"$*\" $$ $(cut -d' ' -f22 /proc/$$/stat) > " + ShellQuote(marker),
    "sleep 20", "");
Directory.CreateDirectory(sessionRoot);
File.WriteAllText(Path.Combine(sessionRoot, token + "-claude"), fake);
var fakeWsl = PathMapping.ToWslPath(Path.Combine(sessionRoot, token + "-claude"));
RunWsl("mkdir -p " + ShellQuote(bin) + " && cp " + ShellQuote(fakeWsl) + " " + ShellQuote(bin + "/claude") + " && chmod +x " + ShellQuote(bin + "/claude"));
var script = "export PATH=" + ShellQuote(bin) + ":$PATH\n" + cli;
if (script.Contains(';')) throw new Exception("WT splits semicolons");
var wt = Launcher.WindowsTerminalArgs([new TabConfig { Name = token, Script = script }], "Ubuntu", window: token);
string[] parts = [];
try
{
    var startup = new Native.Startup { cb = Marshal.SizeOf<Native.Startup>(), desktop = "winsta0\\" + token };
    var command = new StringBuilder(Quote(terminal) + " " + string.Join(' ', wt.Select(Quote)));
    if (!Native.CreateProcess(terminal, command, 0, 0, false, 0x08000000, 0, null, ref startup, out var info))
        throw new System.ComponentModel.Win32Exception();
    Native.CloseHandle(info.thread);
    Native.CloseHandle(info.process);
    process = Process.GetProcessById(info.pid);
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed < TimeSpan.FromSeconds(60))
    {
        focusUnchanged &= Native.GetForegroundWindow() == foreground;
        titles.Clear();
        Native.EnumDesktopWindows(desktop, (window, _) =>
        {
            var title = new StringBuilder(512);
            Native.GetWindowText(window, title, title.Capacity);
            titles.Add(title.ToString());
            if (title.ToString().Contains(token, StringComparison.Ordinal)) hwnd = window;
            return true;
        }, 0);
        markerText = RunWsl("cat " + ShellQuote(marker) + " 2>/dev/null || true").Trim();
        if (markerText.Length > 0) break;
        Thread.Sleep(200);
    }
    parts = markerText?.Split('|') ?? [];
    var passed = parts.Length == 4 && parts[0] == "auto" && (" " + parts[1] + " ").Contains(" --model default ", StringComparison.Ordinal);
    if (!passed)
        { File.WriteAllText(output + ".failure.json", JsonSerializer.Serialize(new { hwndFound = hwnd != 0, markerText, titles, processExited = process.HasExited })); throw new Exception("Command check failed"); }
    if (hwnd != 0) Native.PostMessage(hwnd, 0x0010, 0, 0);
    process.WaitForExit(10000);
    focusUnchanged &= Native.GetForegroundWindow() == foreground;
    File.WriteAllText(output, JsonSerializer.Serialize(new
    {
        passed = true, privateDesktop = true, foregroundUnchanged = focusUnchanged, scriptHasSemicolon = false,
        claudeEffortLevel = parts[0], claudeArguments = parts[1], terminalWindowFound = hwnd != 0, terminalClosed = process.HasExited,
    }, new JsonSerializerOptions { WriteIndented = true }));
    return focusUnchanged ? 0 : 2;
}
finally
{
    if (hwnd != 0) Native.PostMessage(hwnd, 0x0010, 0, 0);
    if (process is { HasExited: false }) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
    process?.Dispose();
    if (parts is [_, _, var pidText, var startText] && int.TryParse(pidText, out var shellPid) && long.TryParse(startText, out var shellStart))
        RunWsl("test $(cut -d' ' -f22 /proc/" + shellPid + "/stat 2>/dev/null) = " + shellStart + " && kill -HUP " + shellPid + " 2>/dev/null || true");
    RunWsl("rm -rf " + ShellQuote(marker) + " " + ShellQuote(bin));
    try { Directory.Delete(sessionRoot, recursive: true); } catch (IOException) { }
    Native.CloseDesktop(desktop);
}

static string RunWsl(string script)
{
    var psi = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in new[] { "-d", "Ubuntu", "-e", "bash", "-c", script }) psi.ArgumentList.Add(arg);
    using var process = Process.Start(psi)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    try
    {
        if (!process.WaitForExit(10000)) throw new TimeoutException("WSL probe timed out");
        if (process.ExitCode != 0) throw new Exception(stderr.GetAwaiter().GetResult());
        return stdout.GetAwaiter().GetResult();
    }
    finally { if (!process.HasExited) process.Kill(entireProcessTree: true); process.WaitForExit(); }
}
static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";
static string Quote(string s)
{
    if (s.Length > 0 && !s.Any(c => char.IsWhiteSpace(c) || c == '"')) return s;
    var b = new StringBuilder("\"");
    var slashes = 0;
    foreach (var c in s)
    {
        if (c == '\\') { slashes++; continue; }
        b.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
        slashes = 0;
    }
    return b.Append('\\', slashes * 2).Append('"').ToString();
}
static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct Startup { public int cb; public string? reserved, desktop, title; public int x,y,width,height,charX,charY,fill,flags; public short show,reservedSize; public nint reservedPtr,input,output,error; }
    [StructLayout(LayoutKind.Sequential)] public struct ProcessInfo { public nint process, thread; public int pid, tid; }
    public delegate bool EnumProc(nint hwnd, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern nint CreateDesktop(string name, string? device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll")] public static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool EnumDesktopWindows(nint desktop, EnumProc callback, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(nint window, StringBuilder title, int count);
    [DllImport("user32.dll")] public static extern bool PostMessage(nint hwnd, uint message, nint wparam, nint lparam);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool CreateProcess(string? application, StringBuilder command, nint processSecurity, nint threadSecurity, bool inherit, uint flags, nint environment, string? directory, ref Startup startup, out ProcessInfo info);
}
