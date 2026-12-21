using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>Settings → AI assistance → Read aloud: voice source, embedded voice downloads (#706) and the system voices' status (#705).</summary>
public partial class EmbeddedSpeechSettingsView : UserControl
{
    public EmbeddedSpeechSettingsView() => InitializeComponent();

    private async void OnDownload(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Control { DataContext: EmbeddedSpeechVoiceOption option })
            await vm.PrepareEmbeddedSpeechAsync(option.Language);
    }

    private void OnOpenSpeechSettings(object? sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.OpenSystemSpeechSettings();

    private void OnCheckSystemVoices(object? sender, RoutedEventArgs e) => _ = (DataContext as MainViewModel)?.RefreshSystemVoicesAsync();

    private void OnCancel(object? sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.CancelEmbeddedSpeech();
}
