using System.Globalization;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>What a paste in the terminal view sends (#396).</summary>
public enum PasteKind { Nothing, Text, Image }

/// <summary>How an agent takes an image from the clipboard (#396).</summary>
public enum ImagePaste
{
    /// <summary>The agent takes no images: nothing is typed and the view says why.</summary>
    Unsupported,
    /// <summary>The agent's own paste key (Ctrl+V) goes to it, and it reads the image from the clipboard itself.</summary>
    Key,
    /// <summary>BoosterAI saves the image as a PNG in the tab's session folder and pastes its path, which the agent attaches.</summary>
    Path,
}

/// <summary>
/// Pasting in the terminal view (#396): text wins (bracketed paste, as before); an image alone goes to the agent the way it takes
/// one. Checked against the real CLIs in WSL with an image in the Windows clipboard:
/// <list type="bullet">
/// <item>claude binds Ctrl+V (and Alt+V) to its image paste in WSL and reads the Windows clipboard itself through powershell.exe
/// (xclip or wl-paste on Linux): <see cref="ImagePaste.Key"/>.</item>
/// <item>codex binds Ctrl+V to its image paste and falls back to powershell.exe in WSL: <see cref="ImagePaste.Key"/>.</item>
/// <item>agy reads the clipboard only through wl-paste or xclip, which WSL usually lacks, but attaches a pasted image path (as when a
/// file is dragged into a terminal): <see cref="ImagePaste.Path"/>.</item>
/// <item>The other agents and the shell take no clipboard images: <see cref="ImagePaste.Unsupported"/>.</item>
/// </list>
/// Saved images live in tabN.paste in the session folder (never in the project) and go when the tab closes (<see cref="Delete"/>),
/// or with the whole session folder after two days (<see cref="TabSession"/>).
/// </summary>
public static partial class ClipboardPaste
{
    /// <summary>
    /// Runs a clipboard access from an event handler that nobody awaits: a failure (the clipboard locked by another program, no
    /// clipboard service) goes to <paramref name="onFailure"/> as a message instead of escaping as an unobserved or fatal exception.
    /// True when it succeeded.
    /// </summary>
    public static async Task<bool> TryAsync(Func<Task> access, Action<string> onFailure)
    {
        try { await access(); return true; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            onFailure(Loc.Format("clipboard.failed", e.Message));
            return false;
        }
    }

    /// <summary>Ctrl+V as a terminal sends it.</summary>
    public const string PasteKey = "\u0016";

    /// <summary>Text wins when the clipboard holds both; an image only when there is no text.</summary>
    public static PasteKind Decide(string? text, bool hasImage) =>
        !string.IsNullOrEmpty(text) ? PasteKind.Text : hasImage ? PasteKind.Image : PasteKind.Nothing;

    /// <summary>How <paramref name="llm"/> takes a clipboard image.</summary>
    public static ImagePaste For(string? llm) => llm switch
    {
        "claude" or "codex" => ImagePaste.Key,
        "agy" => ImagePaste.Path,
        _ => ImagePaste.Unsupported,
    };

    /// <summary>The folder for tab <paramref name="id"/>'s pasted images in the session folder <paramref name="sessionDirectory"/>.</summary>
    public static string Folder(string sessionDirectory, string id) => System.IO.Path.Combine(sessionDirectory, id + ".paste");

    /// <summary>
    /// Writes a new PNG into <paramref name="folder"/> with <paramref name="writePng"/>; its path, or null when it could not be saved
    /// (nothing is left behind then).
    /// </summary>
    public static string? Save(string folder, Action<Stream> writePng, DateTime now)
    {
        string? path = null;
        try
        {
            Directory.CreateDirectory(folder);
            var stem = "clip-" + now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            path = System.IO.Path.Combine(folder, stem + ".png");
            for (var n = 2; File.Exists(path); n++) path = System.IO.Path.Combine(folder, $"{stem}-{n}.png");
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) writePng(file);
            if (new FileInfo(path).Length > 0) return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException) { }
        if (path is not null) try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Removes tab <paramref name="id"/>'s pasted images (the tab closed); a folder in use stays.</summary>
    public static void Delete(string sessionDirectory, string id)
    {
        try
        {
            var folder = Folder(sessionDirectory, id);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_./+:@%,=-]+$")]
    private static partial Regex Plain();

    /// <summary>
    /// The path as it is pasted: bare when it needs no quoting, otherwise in single quotes as a terminal pastes a dragged file
    /// (agy attaches both forms).
    /// </summary>
    public static string PathText(string path) => Plain().IsMatch(path) ? path : "'" + path.Replace("'", "'\\''") + "'";
}
