using Avalonia.Interactivity;

namespace BoosterAI;

public partial class MainWindow
{
    private async void OnWslUpdateInstall(object? sender, RoutedEventArgs e)
    {
        if (!_vm.WslUpdate.CanUpdate || !_vm.CanInstallWslUpdate) return;
        var confirmed = await ConfirmSetupWindow.UpdateWsl().ShowDialog<bool>(this);
        await _vm.WslUpdate.UpdateAsync(confirmed);
    }

    private void OnWslUpdateLater(object? sender, RoutedEventArgs e) => _vm.WslUpdate.Later();

    private async void OnWslUpdateCopy(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } clipboard) await clipboard.SetTextAsync(_vm.WslUpdate.ManualCommand);
    }

    private async void OnWslUpdateHelp(object? sender, RoutedEventArgs e)
    {
        try { if (Avalonia.Controls.TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(new Uri(WslUpdateLogic.HelpUrl)); }
        catch (Exception ex) { _vm.ShowError(ErrorKind.Link, Loc.Format("status.openFailed", ex.Message), () => OnWslUpdateHelp(sender, e)); }
    }
}

public partial class ConfirmSetupWindow
{
    internal static ConfirmSetupWindow UpdateWsl() => new(Loc.Get("wslUpdate.confirm.heading"), Loc.Get("wslUpdate.confirm.body"),
        Loc.Get("wslUpdate.confirm.code"), WslUpdateLogic.UpdateCommand, Loc.Get("wslUpdate.confirm.detail"),
        Loc.Get("wslUpdate.install"), Loc.Get("cancel"));
}
