using Avalonia.Interactivity;
namespace BoosterAI;

public partial class SettingsWindow
{
    private readonly CancellationTokenSource _voiceDeviceRefreshCancel = new();
    private readonly List<Task> _voiceSettingsTasks = [];
    private void ConfigureVoiceSettings()
    {
        VoiceTab.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.TabItem.IsSelectedProperty && VoiceTab.IsSelected) _ = RefreshVoiceDevicesAsync(); };
        Closed += async (_, _) =>
        {
            _voiceDeviceRefreshCancel.Cancel();
            await Task.WhenAll(_voiceSettingsTasks);
            _voiceDeviceRefreshCancel.Dispose();
        };
    }
    internal Task RefreshVoiceDevicesAsync()
    {
        var task = _vm.RefreshVoiceDevicesAsync(_voiceDeviceRefreshCancel.Token); _voiceSettingsTasks.Add(task); return task;
    }
    private async void OnPrepareVoice(object? sender, RoutedEventArgs e)
    {
        await _vm.PrepareVoiceAsync();
    }
    private void OnCancelVoicePreparation(object? sender, RoutedEventArgs e) => _vm.CancelVoicePreparation();
    private void OnRefreshVoiceDevices(object? sender, RoutedEventArgs e) => _ = RefreshVoiceDevicesAsync();
}
