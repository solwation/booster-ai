using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

public partial class SettingsWindow
{
    /// <summary>Removes one downloaded speech-recognition model after the confirmation naming it (#719).</summary>
    private async void OnRemoveVoiceModel(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: VoiceSpeechModelOption option }) return;
        if (_vm.VoiceModelRemovalQuestion(option.Id) is not { } question || !await ModelRemovalPrompt.ConfirmAsync(this, question)) return;
        await _vm.RemoveVoiceModelAsync(option.Id);
    }
}
