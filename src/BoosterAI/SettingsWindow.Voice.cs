using Avalonia.Interactivity;
namespace BoosterAI;

public partial class SettingsWindow
{
    private readonly CancellationTokenSource _voicePreparationCancel = new();
    private void ConfigureVoiceSettings()
    {
        VoiceTab.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.TabItem.IsSelectedProperty && VoiceTab.IsSelected) _vm.RefreshVoiceDevices(); };
        Closed += (_, _) => _voicePreparationCancel.Cancel();
    }
    private async void OnPrepareVoice(object? sender, RoutedEventArgs e) => await _vm.PrepareVoiceAsync(_voicePreparationCancel.Token);
    private void OnRefreshVoiceDevices(object? sender, RoutedEventArgs e) => _vm.RefreshVoiceDevices();
}
