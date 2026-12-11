using Avalonia.Interactivity;

namespace BoosterAI;

public partial class MainWindow
{
    private async void OnMaintenanceRestartNow(object? sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmSetupWindow.MaintenanceRestart(_vm.MaintenanceRestart.Affected).ShowDialog<bool>(this);
        await _vm.MaintenanceRestart.RestartAsync(confirmed);
    }
    private async void OnMaintenanceRestartWait(object? sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmSetupWindow.MaintenanceRestart(_vm.MaintenanceRestart.Affected, wait: true).ShowDialog<bool>(this);
        _vm.MaintenanceRestart.Wait(confirmed);
    }
    private void OnMaintenanceRestartClose(object? sender, RoutedEventArgs e) => _vm.MaintenanceRestart.Dismiss();
    private void OnMaintenanceRestartCancel(object? sender, RoutedEventArgs e) => _vm.MaintenanceRestart.CancelWait();
    private async void OnMaintenanceRestartRetry(object? sender, RoutedEventArgs e) => await _vm.MaintenanceRestart.RetryAsync();

    private async void OnSystemUpdateNow(object? sender, RoutedEventArgs e)
    {
        var update = _vm.SystemUpdate;
        if (!update.CanUpdate || !_vm.CanInstallSystemUpdate) return;
        var plan = update.Plan();
        var confirmed = await ConfirmSetupWindow.SystemUpdate(plan).ShowDialog<bool>(this);
        await update.UpdateAsync(confirmed, plan);
    }

    private void OnSystemUpdateLater(object? sender, RoutedEventArgs e) => _vm.SystemUpdate.Later();

    private async void OnSystemUpdateCopy(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } clipboard) await clipboard.SetTextAsync(_vm.SystemUpdate.ManualCommand);
    }

    private async void OnSystemUpdateHelp(object? sender, RoutedEventArgs e)
    {
        try { if (Avalonia.Controls.TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(new Uri(WslUpdateLogic.HelpUrl)); }
        catch (Exception ex) { _vm.ShowError(ErrorKind.Link, Loc.Format("status.openFailed", ex.Message), () => OnSystemUpdateHelp(sender, e)); }
    }
}

public partial class ConfirmSetupWindow
{
    internal static ConfirmSetupWindow MaintenanceRestart(string affected, bool wait = false) => new(
        Loc.Get("maintenanceRestart.heading"), Loc.Get(wait ? "maintenanceRestart.wait.body" : "maintenanceRestart.body"),
        Loc.Get("maintenanceRestart.affected"), string.IsNullOrWhiteSpace(affected) ? Loc.Get("maintenanceRestart.none") : affected,
        Loc.Get("maintenanceRestart.detail"), Loc.Get(wait ? "maintenanceRestart.wait" : "maintenanceRestart.now"), Loc.Get("cancel"));

    internal static ConfirmSetupWindow SystemUpdate(SystemUpdatePlan plan)
    {
        var commands = new List<string>();
        var details = new List<string>();
        if (plan.Wsl) { commands.Add(WslUpdateLogic.UpdateCommand); details.Add(Loc.Get("systemUpdate.confirm.wsl")); }
        if (plan.AptDistro is { } distro) { commands.Add(AptUpdateLogic.Manual(distro)); details.Add(Loc.Format("systemUpdate.confirm.apt", distro)); }
        return new(Loc.Get("systemUpdate.confirm.heading"), Loc.Get("systemUpdate.confirm.body"),
            Loc.Get(commands.Count > 1 ? "systemUpdate.confirm.codes" : "systemUpdate.confirm.code"), string.Join("\n", commands),
            string.Join("\n\n", details), Loc.Get("systemUpdate.confirm.button"), Loc.Get("cancel"));
    }
}
