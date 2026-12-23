using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>Settings → AI assistance (#670): the agent button opens the tabs' Agent and Model picker for the assistant's selection.</summary>
public partial class SettingsWindow
{
    private AgentModelPickerWindow? _assistantPicker;

    /// <summary>
    /// #705: the system voices' status is checked again each time Settings opens and when AI assistance is selected, in the
    /// background (hidden PowerShell on Windows), so it shows without Preview and after a voice was installed meanwhile.
    /// </summary>
    private void ConfigureSystemVoices()
    {
        Opened += (_, _) => _ = _vm.RefreshSystemVoicesAsync();
        TabsControl.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, TabsControl) && IsVisible && TabsControl.SelectedIndex == AssistantTabIndex)
                _ = _vm.RefreshSystemVoicesAsync();
        };
    }

    /// <summary>
    /// Scrolls AI assistance to the end of Read aloud (#705), where the voices' status, downloads and install help are, for the
    /// main window's notice about a missing voice.
    /// </summary>
    internal void ShowReadAloud()
    {
        var view = EmbeddedSpeechSettings;
        view.BringIntoView(new Avalonia.Rect(0, Math.Max(0, view.Bounds.Height - 1), view.Bounds.Width, 1));
    }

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
