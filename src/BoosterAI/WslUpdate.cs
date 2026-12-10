using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>WSL runtime versions, not the distribution's WSL 1/2 mode or Linux kernel version.</summary>
internal static class WslUpdateLogic
{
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

    public async Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        var info = Prerequisites.Hidden(Path.Combine(Environment.SystemDirectory, "wsl.exe"), args);
        info.Environment["WSL_UTF8"] = "1";
        info.StandardErrorEncoding = Encoding.UTF8;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        Process? process = null;
        try
        {
            process = Process.Start(info);
            if (process is null) return new(false, false, -1, "", clock.Elapsed);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return new(true, false, process.ExitCode, WslHealth.Clean(await output.ConfigureAwait(false) + "\n" + await error.ConfigureAwait(false)), clock.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new(true, true, -1, "", clock.Elapsed);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new(false, false, -1, e.Message, clock.Elapsed);
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                process.Dispose();
            }
        }
    }
}
