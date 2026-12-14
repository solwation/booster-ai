using Avalonia.Interactivity;
namespace BoosterAI;

public partial class SettingsWindow
{
    private readonly CancellationTokenSource _voicePreparationCancel = new();
    private readonly List<Task> _voiceSettingsTasks = [];
    private void ConfigureVoiceSettings()
    {
        VoiceTab.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.TabItem.IsSelectedProperty && VoiceTab.IsSelected) _ = RefreshVoiceDevicesAsync(); };
        Closed += async (_, _) =>
        {
            _voicePreparationCancel.Cancel();
            await Task.WhenAll(_voiceSettingsTasks);
            _voicePreparationCancel.Dispose();
        };
    }
    internal Task RefreshVoiceDevicesAsync()
    {
        var task = _vm.RefreshVoiceDevicesAsync(_voicePreparationCancel.Token); _voiceSettingsTasks.Add(task); return task;
    }
    private async void OnPrepareVoice(object? sender, RoutedEventArgs e)
    {
        var task = _vm.PrepareVoiceAsync(_voicePreparationCancel.Token); _voiceSettingsTasks.Add(task); await task;
    }
    private void OnRefreshVoiceDevices(object? sender, RoutedEventArgs e) => _ = RefreshVoiceDevicesAsync();
}
