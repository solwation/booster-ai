using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>WSL runtime versions, not the distribution's WSL 1/2 mode or Linux kernel version.</summary>
internal static class WslUpdateLogic
{
    internal static bool RequiresRestart(string output) => Regex.IsMatch(WslHealth.Clean(output),
        @"(?i)BOOSTER_WSL_RESTART_REQUIRED|(?:WSL|Windows Subsystem for Linux) (?:must|needs? to|requires?) (?:be )?restart|(?:changes|updates?).{0,80}(?:until|once).{0,30}WSL.{0,30}restart|restart (?:WSL|Windows Subsystem for Linux) (?:to|for)");
    internal const string LatestApi = "https://api.github.com/repos/microsoft/WSL/releases/latest";
    internal const string HelpUrl = "https://learn.microsoft.com/windows/wsl/basic-commands#update-wsl";
    internal const string UpdateCommand = "wsl --update --web-download";
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    internal static bool Due(DateTime? at, DateTime now) => at is null || now - at >= Interval || at > now + TimeSpan.FromMinutes(5);

    internal static Version? Version(string? text)
    {
        if (!System.Version.TryParse(text?.Trim().TrimStart('v', 'V'), out var v) || v.Build < 0) return null;
        return new Version(v.Major, v.Minor, v.Build, Math.Max(0, v.Revision));
    }

    internal static Version? Installed(string output)
    {
        // --version lists WSL first, then the kernel/WSLg/Windows. Never mistake those for WSL.
        var first = WslHealth.Clean(output).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (first is null) return null;
        var match = Regex.Match(first, @"(?<![\d.])\d+\.\d+\.\d+(?:\.\d+)?(?![\d.])\s*$");
        return match.Success ? Version(match.Value) : null;
    }

    internal static Version? Stable(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
            || !root.TryGetProperty("prerelease", out var pre) || pre.ValueKind != JsonValueKind.False
            || !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) return null;
        return Version(tag.GetString());
    }
}

/// <summary>Injectable commands and official release lookup. No command stops WSL or requests elevation.</summary>
internal interface IWslUpdateSteps
{
    bool Supported { get; }
    Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation);
    Task<string> LatestAsync(CancellationToken cancellation);
    async Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation, Action<string, bool> output)
    {
        var result = await RunAsync(args, timeout, cancellation);
        output(result.Output, false);
        return result;
    }
}

internal sealed class WslUpdateSteps : IWslUpdateSteps
{
    public bool Supported => OperatingSystem.IsWindows();
    public async Task<string> LatestAsync(CancellationToken cancellation)
    {
        using var http = UpdateClient.CreateHttp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        return await http.GetStringAsync(WslUpdateLogic.LatestApi, limit.Token).ConfigureAwait(false);
    }

    public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation) => RunAsync(args, timeout, cancellation, (_, _) => { });

    public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation, Action<string, bool> output)
    {
        var info = Prerequisites.Hidden(Path.Combine(Environment.SystemDirectory, "wsl.exe"), args);
        info.Environment["WSL_UTF8"] = "1";
        info.StandardErrorEncoding = Encoding.UTF8;
        return RunProcessAsync(info, timeout, cancellation, output);
    }

    // Injectable process transport lets tests exercise real pipes with harmless local scripts only.
    // The time provider drives the deadline so tests can expire it at a chosen point instead of racing a wall clock.
    internal static async Task<WslCommandResult> RunProcessAsync(ProcessStartInfo info, TimeSpan timeout, CancellationToken cancellation, Action<string, bool> output, TimeProvider? time = null)
    {
        var clock = Stopwatch.StartNew();
        var captured = new MaintenanceOutput();
        using var deadline = new CancellationTokenSource(timeout, time ?? TimeProvider.System);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        // Readers are not stopped by the deadline: text the process wrote before it is still in the pipe and is
        // read after the kill. Only a descendant that escaped the kill and keeps the pipe open ends them early.
        using var reads = new CancellationTokenSource();
        Process? process = null;
        Task stdout = Task.CompletedTask, stderr = Task.CompletedTask;
        var timedOut = false; var exit = -1; string? failure = null;
        async Task Drain(StreamReader reader, bool error)
        {
            var chars = new char[4096];
            while (await reader.ReadAsync(chars.AsMemory(), reads.Token).ConfigureAwait(false) is var length && length > 0)
            {
                var chunk = new string(chars, 0, length);
                captured.Append(chunk, error); output(chunk, error);
            }
        }
        try
        {
            process = Process.Start(info);
            if (process is null) return new(false, false, -1, "", clock.Elapsed);
            process.StandardInput.Close();
            stdout = Drain(process.StandardOutput, false);
            stderr = Drain(process.StandardError, true);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(limit.Token).ConfigureAwait(false);
            exit = process.ExitCode;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { timedOut = true; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { failure = e.Message; }
        finally
        {
            // Kill, then join both pipe readers before disposing the process, including timeout/cancellation paths.
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                try { await Task.WhenAll(stdout, stderr).WaitAsync(DrainGrace).ConfigureAwait(false); }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException) { }
                reads.Cancel();
                try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); }
                catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
                process.Dispose();
            }
        }
        // The snapshot is taken after the readers are joined, so a timeout keeps everything written before it.
        return failure is not null
            ? new(process is not null, false, -1, captured.Snapshot() + "\n" + failure, clock.Elapsed)
            : new(true, timedOut, exit, captured.Snapshot().Trim(), clock.Elapsed);
    }

    /// <summary>How long a killed process's pipes may stay open (held by an escaped descendant) before reading stops.</summary>
    internal static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);
}
