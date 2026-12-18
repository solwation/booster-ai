using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

internal partial class VoicePromptWindow : ZoomableWindow
{
    internal VoicePromptViewModel Model { get; }
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    internal Action<KeyEventArgs>? PushToTalkDown, PushToTalkUp;
    internal Action? PushToTalkLostFocus;
    internal bool Sample;
    internal Action<Key>? DismissKey;
    internal Func<IReadOnlyList<VoiceRecipient>>? RefreshRecipients;
    internal Task Cleanup { get; private set; } = Task.CompletedTask;

    internal VoicePromptWindow(VoicePromptViewModel model)
    {
        Model = model; DataContext = model; InitializeComponent();
        _timer.Tick += (_, _) => model.Tick();
        model.Sent += CloseAfterReceipt;
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(VoicePromptViewModel.CountdownProgress)) SyncCountdownFill(); };
        model.ToneChanged += SyncVoiceArea;
        model.TextLanded += FlashText;
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(VoicePromptViewModel.Level)) SyncLevelRing(); };
        SyncVoiceArea();
        SyncCountdownFill();
        Opened += async (_, _) => { if (!Sample) { _timer.Start(); await model.StartAsync(); } };
        Closed += (_, _) => { _timer.Stop(); model.Sent -= CloseAfterReceipt; model.ToneChanged -= SyncVoiceArea; model.TextLanded -= FlashText; Cleanup = model.DisposeAsync().AsTask(); };
        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => PushToTalkUp?.Invoke(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var control = e.Source as Control;
            // Stopping a recording with the microphone button is not an interaction that cancels automatic sending.
            if (model.IsListening && (control == MicButton || control?.GetVisualAncestors().Contains(MicButton) == true)) return;
            model.UserInteracted(VoiceAutoStop.Pointer);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => _ = StopForFocusLossAsync();
    }
    internal Task StopForFocusLossAsync()
    {
        // KeyUp may go to another application after Alt+Tab. Do not retain a held key indefinitely.
        PushToTalkLostFocus?.Invoke();
        // Only a recording cut short by focus loss stops automatic sending: its text was never reviewed. Once the
        // recording is over, looking at another window (or a terminal taking focus) must not silently stop it (#610).
        if (Model.IsListening) Model.UserInteracted(VoiceAutoStop.Focus);
        return Model.StopAsync();
    }
    private static readonly string[] Tones = Enum.GetNames<VoiceTone>().Select(t => t.ToLowerInvariant()).ToArray();
    private string _tone = "";
    /// <summary>The voice area's tone class (#590) and whether its spinner turns (still with animations off and in still screenshots).</summary>
    private void SyncVoiceArea()
    {
        var tone = Model.Tone.ToString().ToLowerInvariant();
        if (tone != _tone)
        {
            _tone = tone;
            foreach (var name in Tones) VoiceCard.Classes.Set(name, name == tone);
        }
        BusySpinner.Classes.Set("spin", Model.ShowsSpinner && TabViewModel.SpinAnimates);
        SyncLevelRing();
    }
    /// <summary>The ring around the stop button swells with the microphone level; a render transform, so nothing moves in the layout.</summary>
    private void SyncLevelRing()
    {
        var scale = Model.IsListening ? 1 + 0.32 * Math.Sqrt(Math.Clamp(Model.Level / 100, 0, 1)) : 1;
        var text = FormattableString.Invariant($"scale({scale:0.###})");
        if (LevelRing.Tag as string == text) return;
        LevelRing.Tag = text; LevelRing.RenderTransform = TransformOperations.Parse(text);
    }
    /// <summary>
    /// New text landed (#591): the text card's tint shows at once and fades over 0.7 s (opacity only, nothing moves).
    /// Off with the system's animations off and in still screenshots.
    /// </summary>
    private void FlashText()
    {
        if (!TabViewModel.SpinAnimates) return;
        var transitions = TextFlash.Transitions;
        TextFlash.Transitions = null; TextFlash.Opacity = 0.14;
        Dispatcher.UIThread.Post(() => { TextFlash.Transitions = transitions; TextFlash.Opacity = 0; }, DispatcherPriority.Background);
    }
    /// <summary>How long "Skickat till …" shows before the window closes after a successful send (#592).</summary>
    internal TimeSpan SentReceiptTime { get; set; } = TimeSpan.FromMilliseconds(700);
    private void CloseAfterReceipt()
    {
        if (SentReceiptTime <= TimeSpan.Zero) { Close(); return; }
        _ = Task.Delay(SentReceiptTime).ContinueWith(_ => Dispatcher.UIThread.Post(Close), TaskScheduler.Default);
    }
    /// <summary>The countdown's fill on Skicka: a horizontal scale from the left, so the button's layout never changes.</summary>
    private void SyncCountdownFill()
    {
        var progress = Model.CountdownProgress;
        var text = FormattableString.Invariant($"scaleX({progress:0.###})");
        if (CountdownFill.Tag as string == text) return;
        CountdownFill.Tag = text; CountdownFill.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse(text);
    }
    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        PushToTalkDown?.Invoke(e);
        if (e.Handled) return;
        Model.UserInteracted(VoiceAutoStop.Key);
        if (e.Key == Key.Escape) { e.Handled = true; DismissKey?.Invoke(e.Key); Close(); }
        else if (e.Key == Key.Return && e.KeyModifiers == KeyModifiers.None && AnswerText.IsKeyboardFocusWithin)
        {
            // Enter in the answer field answers the question (#568); it never sends.
            e.Handled = true; _ = Model.AnswerAsync();
        }
        else if (e.Key == Key.Return && e.KeyModifiers == KeyModifiers.None)
        {
            // Return is consumed even while loading; it must never reach the recipient terminal.
            e.Handled = true; DismissKey?.Invoke(e.Key); _ = Model.SendAsync();
        }
    }
    private void OnRecipientsOpened(object? sender, EventArgs e)
    {
        Model.UserInteracted();
        if (RefreshRecipients is not null) Model.UpdateRecipients(RefreshRecipients());
    }
    /// <summary>The microphone button (#590): stops a recording, or starts one after refreshing the recipients.</summary>
    private async void OnMic(object? sender, RoutedEventArgs e)
    {
        if (Model.MicAction is not (VoiceMicAction.Stop or VoiceMicAction.None) && RefreshRecipients is not null) Model.UpdateRecipients(RefreshRecipients());
        await Model.ToggleRecordingAsync();
    }
    private async void OnRewrite(object? sender, RoutedEventArgs e) => await Model.RewriteAsync();
    private async void OnAnswer(object? sender, RoutedEventArgs e) => await Model.AnswerAsync();
    private async void OnUseBase(object? sender, RoutedEventArgs e) => await Model.UseInstalledBaseAsync();
    private void OnSkipQuestion(object? sender, RoutedEventArgs e) => Model.SkipQuestion();
    private void OnClear(object? sender, RoutedEventArgs e) => Model.Clear();
    private void OnSend(object? sender, RoutedEventArgs e) => _ = Model.SendAsync();
    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
