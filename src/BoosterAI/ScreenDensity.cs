using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace BoosterAI;

/// <summary>
/// A screen's physical density for the automatic window zoom (#301), in logical pixels per inch. Windows reads the monitor's
/// raw DPI (<c>GetDpiForMonitor</c> with <c>MDT_RAW_DPI</c>, from the size the monitor reports in its EDID); Linux and macOS give
/// no physical size through Avalonia, so there the density is unknown and the factor stays 1.
/// </summary>
public static class ScreenDensity
{
    /// <summary>The raw DPI of a screen, null when unknown; tests replace it.</summary>
    internal static Func<Screen, double?> RawDpi { get; set; } = WindowsRawDpi;

    /// <summary>The screen's density in logical pixels per inch, null when unknown or implausible.</summary>
    public static double? Of(Screen screen)
    {
        try { return MainZoom.Density(RawDpi(screen), screen.Scaling); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// The automatic zoom factor for a window on <paramref name="current"/> among <paramref name="all"/> connected screens
    /// (<see cref="MainZoom.AutoFactor"/>); 1 when the window's screen is unknown.
    /// </summary>
    public static double Factor(Screen? current, IEnumerable<Screen> all) =>
        current is null ? 1 : MainZoom.AutoFactor(Of(current), all.Select(Of));

    private const int MdtRawDpi = 2;

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private static double? WindowsRawDpi(Screen screen)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (screen.TryGetPlatformHandle() is not { } handle || handle.Handle == IntPtr.Zero
                || !string.Equals(handle.HandleDescriptor, "HMonitor", StringComparison.OrdinalIgnoreCase)) return null;
            // S_OK is 0; some drivers report 0 or a placeholder, which MainZoom.Density treats as unknown.
            return GetDpiForMonitor(handle.Handle, MdtRawDpi, out var x, out _) == 0 ? x : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { return null; }
    }
}
