using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoosterAI;

/// <summary>
/// Normal client size in device-independent pixels, the maximized flag and the normal top-left (physical pixels) with the
/// screen it was on; minimizing never replaces them. Files from before the position was saved have X, Y and Screen null.
/// </summary>
internal sealed record MainWindowSize(double Width = 1100, double Height = 560, bool Maximized = false,
    int? X = null, int? Y = null, ScreenArea? Screen = null)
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
internal partial class MainWindowSizeJson : JsonSerializerContext;
