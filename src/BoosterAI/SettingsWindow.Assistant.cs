using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>Settings → AI assistance (#670): the agent button opens the tabs' Agent and Model picker for the assistant's selection.</summary>
public partial class SettingsWindow
{
    private AgentModelPickerWindow? _assistantPicker;

    private async void OnAssistantChoice(object? sender, RoutedEventArgs e) => await OpenAssistantPickerAsync();

    /// <summary>Opens the picker in its assistant mode; confirming saves the selection (<see cref="MainViewModel.SetAssistantSelection"/>), Avbryt discards it.</summary>
    internal async Task OpenAssistantPickerAsync()
    {
        if (_assistantPicker is { } open) { open.Activate(); return; }
        var picker = _assistantPicker = new AgentModelPickerWindow(new(_vm)) { ZoomState = _vm.WindowZoom };
        AssistantChoiceButton.Classes.Add("open");
        try { await picker.ShowDialog<bool>(this); }
        finally
        {
            _assistantPicker = null;
            AssistantChoiceButton.Classes.Remove("open");
            if (AssistantChoiceButton.IsEffectivelyVisible) AssistantChoiceButton.Focus(NavigationMethod.Tab);
        }
    }
}
