using System.ComponentModel;
using System.Diagnostics;

namespace BoosterAI;

/// <summary>
/// Opens a web page in the system's default handler. A missing browser or URL handler must never end the app
/// (#175): the failure is swallowed and reported as false; a button then says so (<see cref="LinkFailedWindow"/>, #750).
/// </summary>
public static class ExternalLink
{
    /// <summary>Headless screenshots never start a browser.</summary>
    public static bool Open(string url) => !Screenshot.Active && Open(url, psi => Process.Start(psi));

    /// <summary>Terminal text may only open an absolute HTTP(S) URL, never a file, command or other protocol.</summary>
    internal static bool IsHttp(string url) => !url.Any(char.IsControl)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);

    internal static bool OpenHttp(string url) => IsHttp(url) && Open(url);

    internal static bool Open(string url, Func<ProcessStartInfo, Process?> start)
    {
        try
        {
            start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
