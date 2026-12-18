using Avalonia.Controls;

namespace BoosterAI;

/// <summary>
/// The close button setting (#657, <see cref="AppConfig.CloseButton"/>): what the user's own close (X, Alt+F4) does.
/// <see cref="Exit"/> quits (asking first while tabs are open, #393/#607), <see cref="Minimize"/> minimizes the window to the
/// taskbar, <see cref="Tray"/> hides it in the notification area (Windows only; elsewhere it minimizes). An empty stored value
/// means the platform default (<see cref="Default"/>): Minimize on Windows, Exit on Linux and macOS, where X always quit before.
/// </summary>
public static class CloseButtonPolicy
{
    public const string Exit = "exit", Minimize = "minimize", Tray = "tray";
    public static readonly string[] All = [Exit, Minimize, Tray];

    /// <summary>Windows is the only platform with a tray icon (Linux trays need a StatusNotifierItem host, missing on plain GNOME).</summary>
    public static bool TrayPlatform => OperatingSystem.IsWindows();

    /// <summary>The default where nothing was chosen: Minimize to the taskbar on Windows (#657), Exit where no tray existed and X always quit.</summary>
    public static string Default(bool trayPlatform) => trayPlatform ? Minimize : Exit;

    /// <summary>The value kept in the config: a known mode, or empty for the platform default (an unknown value too).</summary>
    public static string Normalize(string? mode) => mode is Exit or Minimize or Tray ? mode : "";

    /// <summary>The chosen mode, or the platform default when none was chosen.</summary>
    public static string Resolve(string? mode, bool trayPlatform) => Normalize(mode) is { Length: > 0 } m ? m : Default(trayPlatform);

    /// <summary>The choices Settings offers: the tray only where a tray icon exists.</summary>
    public static string[] Offered(bool trayPlatform) => trayPlatform ? All : [Exit, Minimize];

    /// <summary>The mode in effect: <see cref="Tray"/> without a tray falls back to <see cref="Minimize"/>, so the window never disappears.</summary>
    public static string Effective(string? mode, bool trayPlatform) =>
        Resolve(mode, trayPlatform) is var m && m == Tray && !trayPlatform ? Minimize : m;

    /// <summary>
    /// The stored value for the old checkbox <c>"MinimizeToTray"</c> (before #657), which acted only where a tray existed. On
    /// Windows on (the old default, which hid the window in the tray) becomes empty, the platform default, so these users now
    /// get the taskbar instead of the tray: intentional, the user's choice in #657. Only Windows off, which quit, is stored as
    /// <see cref="Exit"/>. On Linux and macOS X always quit, so either value becomes empty, whose default quits as before.
    /// A value equal to the platform default is never stored, so a config copied between platforms follows each default.
    /// </summary>
    public static string Migrate(bool minimizeToTray, bool trayPlatform) => trayPlatform && !minimizeToTray ? Exit : "";
}

/// <summary>What the main window does with a close request (#657).</summary>
public enum CloseAction
{
    /// <summary>Goes on to the exit flow: closes, or asks first while tabs are open (<see cref="TrayPolicy.AsksOnClose"/>).</summary>
    Close,
    /// <summary>Minimizes the window to the taskbar.</summary>
    Minimize,
    /// <summary>Hides the window in the tray icon.</summary>
    Hide,
}

/// <summary>Decides when the main window minimizes or goes to the tray instead of closing.</summary>
public static class TrayPolicy
{
    /// <summary>
    /// What a close request does (#657). Only the user's own close (X, Alt+F4) follows the close button setting, never a
    /// programmatic Close (Close after Start, an update restart), an application or OS shutdown, or a requested real quit.
    /// A close of a window that is already minimized (the taskbar's Close window) quits, so the Minimize mode keeps a way out
    /// where no tray icon offers Quit. <paramref name="trayAvailable"/> is probed only for the tray mode, since probing shows the icon.
    /// <paramref name="mode"/> is the resolved mode (<see cref="CloseButtonPolicy.Resolve"/>); anything else quits as before #657.
    /// </summary>
    public static CloseAction OnClose(string? mode, Func<bool> trayAvailable, WindowCloseReason reason, bool programmatic, bool quitRequested, bool minimized)
    {
        if (!AsksOnClose(reason, programmatic, quitRequested) || minimized) return CloseAction.Close;
        return mode switch
        {
            CloseButtonPolicy.Minimize => CloseAction.Minimize,
            CloseButtonPolicy.Tray => trayAvailable() ? CloseAction.Hide : CloseAction.Minimize, // never an invisible app without a tray
            _ => CloseAction.Close,
        };
    }

    /// <summary>
    /// True when a close that does not hide to the tray asks before exiting while tabs are open (#393): only the user's own close
    /// (X, Alt+F4), never a programmatic Close (an update restart, Close after Start), an OS shutdown or an already confirmed quit.
    /// </summary>
    public static bool AsksOnClose(WindowCloseReason reason, bool programmatic, bool quitRequested) =>
        !quitRequested && !programmatic && reason == WindowCloseReason.WindowClosing;

    /// <summary>
    /// True when minimizing (the Minimize button, After Start's Minimize, the exit question's Minimize) should hide the window
    /// from the taskbar and leave only the tray icon: only in the tray mode with a tray. The tray is probed only then.
    /// </summary>
    public static bool HideOnMinimize(string? mode, Func<bool> trayAvailable) =>
        mode == CloseButtonPolicy.Tray && trayAvailable();
}

/// <summary>The "After Start" setting: what the main window does once Start has opened the tabs.</summary>
public static class AfterLaunchPolicy
{
    public const string Keep = "keep", Minimize = "minimize", Close = "close";
    public static readonly string[] All = [Keep, Minimize, Close];

    /// <summary>An unknown or missing value reads as <see cref="Keep"/>.</summary>
    public static string Normalize(string? mode) => mode is Minimize or Close ? mode : Keep;

    /// <summary>The window actions after Start. Windows shows the tray icon unless the app closes.</summary>
    public static (bool Close, bool ShowTray, bool Minimize) Decide(string? mode, bool windows)
    {
        mode = Normalize(mode);
        return (mode == Close, windows && mode != Close, mode == Minimize);
    }
}
