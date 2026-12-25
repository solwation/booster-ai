using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

public partial class MainWindow
{
    private TabViewModel? _voiceSelected;
    private VoicePromptWindow? _voiceWindow;
    private bool _voiceKeyHeld;
    private Key? _voiceDismissKey;
    internal TabViewModel? VoiceSelected => _voiceSelected;

    // Focus moving into the popup must not end a held key. Leaving both windows does.
    private void EndVoiceUnlessInPopup()
    {
        if (_voiceWindow?.IsActive == true) return;
        _voiceKeyHeld = false; if (_voiceWindow is { } popup) _ = popup.Model.StopAsync();
    }

    private void SetUpVoice()
    {
        // macOS preview (#618): no capture there yet, so no button, key or popup (the main button hides by binding).
        if (!PlatformSupport.Voice) return;
        AddHandler(KeyDownEvent, OnVoiceKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnVoiceKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if ((e.Source as Control)?.DataContext is TabViewModel row) SelectVoiceRow(row);
        }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => Dispatcher.UIThread.Post(EndVoiceUnlessInPopup);
        Closing += (_, _) => _voiceWindow?.Close();
        Closed += (_, _) => { _voiceKeyHeld = false; _voiceWindow?.Close(); };
        AddVoiceButton(TerminalPage);
    }

    /// <summary>The window voice input was asked for in: its focused pane is the recipient and it owns the popup (#761).</summary>
    private DetachedTerminalWindow? _voiceDetached;

    internal void SetUpDetachedVoice(DetachedTerminalWindow window)
    {
        if (!PlatformSupport.Voice) return;
        window.AddHandler(KeyDownEvent, (sender, e) => { if (_voiceWindow is null) _voiceDetached = window; OnVoiceKeyDown(sender, e); }, RoutingStrategies.Tunnel);
        window.AddHandler(KeyUpEvent, OnVoiceKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.Deactivated += (_, _) => Dispatcher.UIThread.Post(EndVoiceUnlessInPopup);
        AddVoiceButton(window.View, window);
    }

    private void AddVoiceButton(TerminalView view, DetachedTerminalWindow? window = null)
    {
        var microphoneButton = new Button
        {
            Name = "TerminalVoiceButton",
            // The terminal has its own data context. Both buttons follow the main window's talk key.
            Content = _vm, ContentTemplate = MainVoiceButton.ContentTemplate, Classes = { "main-action", "secondary", "terminal-voice" },
            VerticalAlignment = VerticalAlignment.Center,
            [ToolTip.TipProperty] = Loc.Get("voice.button"),
            [Avalonia.Automation.AutomationProperties.NameProperty] = Loc.Get("voice.button")
        };
        microphoneButton.Click += (sender, e) => { if (_voiceWindow is null) _voiceDetached = window; OnVoice(sender, e); };
        if (view.FindControl<StackPanel>("TopRightControls") is { } controls)
            controls.Children.Insert(Math.Min(2, controls.Children.Count), microphoneButton);
    }
    private bool IsVoiceKey(KeyEventArgs e) => _vm.VoiceKeys.Contains(_vm.VoicePushToTalkKey) && Enum.TryParse<Key>(_vm.VoicePushToTalkKey, out var key) && e.Key == key;
    private void OnVoiceKeyDown(object? sender, KeyEventArgs e)
    {
        if (_voiceDismissKey == e.Key) { e.Handled = true; return; }
        if (e.Handled || !IsVoiceKey(e) || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        if (_voiceKeyHeld) return;
        _voiceKeyHeld = true;
        if (_voiceWindow is null) OpenVoice();
        else if (_voiceWindow.Model.CanEdit) _ = _voiceWindow.Model.StartAsync();
    }
    private void OnVoiceKeyUp(object? sender, KeyEventArgs e)
    {
        if (_voiceDismissKey == e.Key) { e.Handled = true; _voiceDismissKey = null; return; }
        if (!IsVoiceKey(e)) return;
        e.Handled = true;
        if (!_voiceKeyHeld) return;
        _voiceKeyHeld = false;
        if (_voiceWindow is { } popup) _ = popup.Model.StopAsync();
    }
    private void SelectVoiceRow(TabViewModel row)
    {
        _voiceSelected = row;
        foreach (var border in this.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("row")))
            border.Classes.Set("voice-selected", ReferenceEquals(border.DataContext, row));
    }
    private void OnVoice(object? sender, RoutedEventArgs e)
    {
        if (_voiceWindow is { } popup) { if (popup.Model.IsListening) _ = popup.Model.StopAsync(); popup.Activate(); }
        else OpenVoice();
    }
    private void OpenVoice()
    {
        if (!PlatformSupport.Voice) return;
        var inTerminal = _voiceDetached is not null || _terminalOpen;
        var selected = _voiceDetached is { } detached ? detached.FocusedTab : _terminalOpen ? TerminalViewTab : _voiceSelected;
        var pairs = _vm.Tabs.Select(t => (Tab: t, Recipient: _vm.VoiceRecipientFor(t))).Where(p => p.Recipient is not null).ToList();
        var recipients = pairs.Select(p => p.Recipient!).ToList();
        var recipient = pairs.FirstOrDefault(p => p.Tab == selected).Recipient;
        if (recipient is null && (selected is not null || inTerminal))
        {
            // An inactive selection or standalone shell must not silently target another running agent.
            recipient = new(selected?.Name ?? Loc.Get("voice.recipient.invalid"), () => false, (_, _) => Task.FromResult(false));
            recipients.Insert(0, recipient);
        }
        var model = new VoicePromptViewModel(VoiceServices.Runtime, VoiceServices.Refiner, _vm.VoiceOptions,
            recipients, recipient);
        model.ModelChosen = id => _vm.VoiceSpeechModel = id;
        var popup = _voiceWindow = new VoicePromptWindow(model) { ZoomState = _vm.WindowZoom };
        popup.DismissKey = key => _voiceDismissKey = key;
        popup.RefreshRecipients = () => _vm.Tabs.Select(_vm.VoiceRecipientFor).OfType<VoiceRecipient>().ToList();
        popup.PushToTalkDown = e => OnVoiceKeyDown(popup, e);
        popup.PushToTalkUp = e => OnVoiceKeyUp(popup, e);
        popup.PushToTalkLostFocus = () => _voiceKeyHeld = false;
        popup.Closed += (_, _) => { _voiceWindow = null; _voiceDetached = null; /* The held key is cleared by KeyUp, not repeat KeyDown. */ };
        popup.Show(_voiceDetached ?? (Window)this);
    }

    private bool SelectVoiceRowWithKey(KeyEventArgs e, TabViewModel row)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Up or Key.Down) || e.Source is TextBox or ComboBox) return false;
        var rows = _vm.VisibleTabs.ToList(); var index = rows.IndexOf(row);
        if (index < 0 || rows.Count == 0) return false;
        var next = rows[Math.Clamp(index + (e.Key == Key.Up ? -1 : 1), 0, rows.Count - 1)];
        SelectVoiceRow(next);
        this.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row") && b.DataContext == next)?.Focus();
        e.Handled = true; return true;
    }
}
