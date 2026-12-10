using Avalonia.Interactivity;

namespace BoosterAI;

public partial class MainWindow
{
    private async void OnAptUpdateInstall(object? sender, RoutedEventArgs e)
    {
        if (!_vm.AptUpdate.CanUpdate || !_vm.CanInstallAptUpdate) return;
        var distro = _vm.AptUpdate.Distro;
        var confirmed = await ConfirmSetupWindow.UpdateApt(distro).ShowDialog<bool>(this);
        await _vm.AptUpdate.UpdateAsync(confirmed, distro);
    }
    private void OnAptUpdateLater(object? sender, RoutedEventArgs e) => _vm.AptUpdate.Later();
    private async void OnAptUpdateCopy(object? sender, RoutedEventArgs e)
    { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(_vm.AptUpdate.ManualCommand); }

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
    internal static ConfirmSetupWindow UpdateApt(string distro) => new(Loc.Get("apt.confirm.heading"), Loc.Format("apt.confirm.body", distro),
        Loc.Get("wslUpdate.confirm.code"), AptUpdateLogic.Manual(distro), Loc.Get("apt.confirm.detail"),
        Loc.Get("apt.install"), Loc.Get("cancel"));

    internal static ConfirmSetupWindow UpdateWsl() => new(Loc.Get("wslUpdate.confirm.heading"), Loc.Get("wslUpdate.confirm.body"),
        Loc.Get("wslUpdate.confirm.code"), WslUpdateLogic.UpdateCommand, Loc.Get("wslUpdate.confirm.detail"),
        Loc.Get("wslUpdate.install"), Loc.Get("cancel"));
}
