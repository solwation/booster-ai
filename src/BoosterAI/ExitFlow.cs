namespace BoosterAI;

/// <summary>What exiting BoosterAI does after its question (#393): exit, minimize instead (to the taskbar or the tray, #657), or nothing.</summary>
public enum ExitOutcome { Exit, Minimize, Stay }

public sealed partial class MainViewModel
{
    /// <summary>How long Exit waits for Windows Terminal to close a window whose tabs all ended, before it asks the window to close.</summary>
    internal TimeSpan ExitWindowGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether exiting asks first (#393): on Windows, while a tab has a terminal open. Exiting then also ends the tabs, since
    /// their Windows Terminal window is hidden. On Linux only while a tab runs without a window (#566, #576): tabs started
    /// headless keep asking even after "Open the tabs in a terminal window" is turned on, while tabs started in a visible
    /// terminal window keep running there even after it is turned off. Legacy sessions without that flag fall back to
    /// <see cref="TerminalsHidden"/>.
    /// </summary>
    internal bool AsksBeforeExit => TerminalHider.Supported && Tabs.Any(t =>
        t.HasOpenTerminal && (OperatingSystem.IsWindows() || (t.Track?.Headless ?? TerminalsHidden)));

    /// <summary>
    /// Exit (#393, #607): the close button when it does not hide to the tray, or the tray's Quit. With tabs open it asks
    /// "Vill du verkligen avsluta? Dina agenter slutar då att arbeta." with Minimize (the default; to the taskbar or the tray, #657), Save and quit,
    /// Cancel, and an explicit non-default Force close quick option. Save and quit closes the tabs through Close all's save flow
    /// (<paramref name="close"/> starts the operation and shows its progress dialog; agents save, commit and push, shells close);
    /// Force close skips save turns and closes the tabs immediately through the same progress dialog. Once every tab has closed,
    /// BoosterAI's Windows Terminal windows close too. A close that is cancelled or fails keeps BoosterAI open and never forces
    /// automatically. Never shows a terminal window.
    /// </summary>
    /// <summary>The exit question's Minimize hides in the tray only with the close button set to the tray where one exists (#657).</summary>
    internal bool ExitMinimizesToTray => CloseButtonPolicy.Effective(CloseButton, CloseButtonPolicy.TrayPlatform) == CloseButtonPolicy.Tray;

    internal async Task<ExitOutcome> RequestExitAsync(Func<ChoiceQuestion, Task<ChoiceAnswer>> ask, Func<CloseAllOperation, Task> close)
    {
        if (MaintenanceRestart.IsBusy) return ExitOutcome.Stay;
        if (SystemUpdate.DeferExit()) return ExitOutcome.Stay;
        if (IsClosingAll) return ExitOutcome.Stay; // its own dialog is open; finishing or cancelling it comes first
        if (!AsksBeforeExit) return ExitOutcome.Exit;
        var force = false;
        switch (await ask(ChoiceQuestion.Exit(ExitMinimizesToTray)))
        {
            case ChoiceAnswer.Confirm: return ExitOutcome.Minimize;
            case ChoiceAnswer.Alternative: break;
            case ChoiceAnswer.Danger: force = true; break;
            default: return ExitOutcome.Stay;
        }
        var windows = TerminalWindowNames(); // before the tabs close: a closed tab still knows its session
        var operation = PrepareCloseAll(force: force);
        await close(operation);
        if (!operation.Started || operation.Active || operation.Tabs.Any(t => t.Phase != ClosePhase.Closed)) return ExitOutcome.Stay;
        await TerminalHider.CloseWindowsAsync(windows, ExitWindowGrace);
        return ExitOutcome.Exit;
    }
}
