using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>The banner when WSL did not answer before a start (#389): Restart WSL, Try again, Copy diagnostics and close.</summary>
public partial class MainWindow
{
    /// <summary>Restart WSL ends every WSL tab, so it asks first; the shutdown and the new check run off the UI thread.</summary>
    private async void OnWslDownRestart(object? sender, RoutedEventArgs e)
    {
        if (!_vm.WslDown.CanAct) return;
        var confirmed = await ConfirmSetupWindow.ShutdownWsl(rescue: true).ShowDialog<bool>(this);
        await _vm.RestartWslAsync(confirmed);
    }

    private void OnWslDownRetry(object? sender, RoutedEventArgs e) => _vm.WslDown.Retry();

    private async void OnWslDownCopy(object? sender, RoutedEventArgs e)
    {
        if (_vm.WslDown.Diagnostics is not { Length: > 0 } text || Clipboard is not { } clipboard) return;
        if (await ClipboardPaste.TryAsync(() => clipboard.SetTextAsync(text), m => _vm.ShowError(ErrorKind.Link, m, () => OnWslDownCopy(sender, e))))
            _vm.ShowStatus(Loc.Get("wslDown.copied"));
    }

    private void OnWslDownDetails(object? sender, RoutedEventArgs e) => _vm.WslDown.ShowDiagnostics = !_vm.WslDown.ShowDiagnostics;

    private void OnWslDownClose(object? sender, RoutedEventArgs e) => _vm.WslDown.Hide();
}
