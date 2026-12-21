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
            await vm.PrepareEmbeddedSpeechAsync(option.Voice.Id);
    }

    private void OnOpenSpeechSettings(object? sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.OpenSystemSpeechSettings();

    private void OnCheckSystemVoices(object? sender, RoutedEventArgs e) => _ = (DataContext as MainViewModel)?.RefreshSystemVoicesAsync();

    private void OnCancel(object? sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.CancelEmbeddedSpeech();

    /// <summary>Removes one downloaded voice after the confirmation naming it (#719).</summary>
    private async void OnRemove(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control { DataContext: EmbeddedSpeechVoiceOption option }) return;
        if (vm.EmbeddedSpeechRemovalQuestion(option.Voice.Id) is not { } question || !await ModelRemovalPrompt.ConfirmAsync(this, question)) return;
        await vm.RemoveEmbeddedSpeechAsync(option.Voice.Id);
    }
}
