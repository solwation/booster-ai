using Avalonia.Interactivity;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>The notice for read-aloud that stayed silent for lack of a voice (#705): its actions and close button.</summary>
public partial class MainWindow
{
    private void OnSpeechNoticeClose(object? sender, RoutedEventArgs e) => _vm.VoiceNotice.Hide();

    /// <summary>Windows' speech settings; the notice stays, since installing the voice happens outside BoosterAI.</summary>
    private void OnSpeechNoticeWindows(object? sender, RoutedEventArgs e) => _vm.OpenSystemSpeechSettings();

    /// <summary>Settings → AI assistance at Read aloud, where the voice source and the voices' status are.</summary>
    private async void OnSpeechNoticeSettings(object? sender, RoutedEventArgs e)
    {
        _vm.VoiceNotice.Hide();
        await OpenReadAloudSettingsAsync();
    }

    /// <summary>The click approves the built-in voice's download (#706); Settings shows its progress.</summary>
    private async void OnSpeechNoticeDownload(object? sender, RoutedEventArgs e)
    {
        var download = _vm.DownloadNoticeVoiceAsync();
        await OpenReadAloudSettingsAsync();
        await download;
    }

    private async Task OpenReadAloudSettingsAsync()
    {
        var settings = new SettingsWindow(_vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex };
        settings.Opened += (_, _) => Dispatcher.UIThread.Post(settings.ShowReadAloud, DispatcherPriority.Loaded);
        await settings.ShowDialog(this);
    }
}
