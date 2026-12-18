using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoosterAI;

/// <summary>
/// Normal client size in device-independent pixels and the normal top-left in physical pixels, with its screen.
/// FullScreen records the visible mode separately from Maximized, which is the mode to return to when leaving full screen.
/// Snap (Windows only, #643) is the snapped frame shown instead of the normal one; the normal size stays the size before snapping.
/// </summary>
internal sealed record MainWindowSize(double Width = 1100, double Height = 560, bool Maximized = false,
    int? X = null, int? Y = null, ScreenArea? Screen = null, bool FullScreen = false, WindowSnap? Snap = null)
{
    internal bool Valid => double.IsFinite(Width) && double.IsFinite(Height)
        && Width >= 900 && Height >= 380 && Width <= 100000 && Height <= 100000;

    internal MainWindowSize Observe(double width, double height, bool normal, bool maximized)
    {
        if (!normal && !maximized) return this; // minimized or full screen: keep the last normal/maximized placement
        var next = normal ? this with { Width = width, Height = height, Maximized = false } : this with { Maximized = maximized };
        return next.Valid ? next : this;
    }

    /// <summary>Records where the normal window is; ignored for a screen that is not known.</summary>
    internal MainWindowSize AtPosition(int x, int y, ScreenArea? screen) =>
        screen is null ? this : this with { X = x, Y = y, Screen = screen };

    internal static string StateFile => ConfigStore.FileNextToConfig("main-window.json");

    internal static MainWindowSize Read(string file)
    {
        try
        {
            var size = JsonSerializer.Deserialize(File.ReadAllText(file), MainWindowSizeJson.Default.MainWindowSize);
            return size is { Valid: true } ? size : new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    internal void Save(string file)
    {
        if (!Valid) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            var temporary = file + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, MainWindowSizeJson.Default.MainWindowSize));
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Retry on the next resize. */ }
    }
}

[JsonSerializable(typeof(MainWindowSize))]
[JsonSerializable(typeof(ScreenArea))]
[JsonSerializable(typeof(WindowSnap))]
internal partial class MainWindowSizeJson : JsonSerializerContext;
