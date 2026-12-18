using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
namespace BoosterAI;

public partial class SettingsWindow
{
    private readonly CancellationTokenSource _voiceDeviceRefreshCancel = new();
    private readonly List<Task> _voiceSettingsTasks = [];
    private void ConfigureVoiceSettings()
    {
        VoiceTab.PropertyChanged += (_, e) =>
        {
            if (e.Property == TabItem.IsSelectedProperty && VoiceTab.IsSelected)
            {
                _vm.RefreshVoiceModelStatuses(updateStatusText: false);
                _ = RefreshVoiceDevicesAsync();
            }
        };
        Opened += (_, _) =>
        {
            if (VoiceTab.IsSelected)
                _vm.RefreshVoiceModelStatuses(updateStatusText: string.IsNullOrEmpty(_vm.VoicePreparation));
        };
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
    /// <summary>The AI assistance tab (#665), where Röstförbättring and the agent, model and account are chosen.</summary>
    internal const int AssistantTabIndex = 6;
    private void OnOpenAssistant(object? sender, RoutedEventArgs e) => SelectedTabIndex = AssistantTabIndex;
    private void OnUseInstalledBase(object? sender, RoutedEventArgs e) => _vm.UseInstalledBaseVoiceModel();
    private void OnVoiceModelCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: VoiceSpeechModelOption option } && option.CanSelect)
            _vm.VoiceSpeechModel = option.Id;
    }
    private void OnRefreshVoiceDevices(object? sender, RoutedEventArgs e) => _ = RefreshVoiceDevicesAsync();
}
