using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class VoiceUiTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-voice-ui-").FullName;
    private readonly string _language = Loc.Language;
    private readonly IVoiceRuntime? _runtime = VoiceServices.Runtime;
    private readonly IVoicePromptRefiner? _refiner = VoiceServices.Refiner;
    public VoiceUiTests() { ConfigStore.UseFile(Path.Combine(_root, "config.json")); }
    public void Dispose() { VoiceServices.Runtime = _runtime; VoiceServices.Refiner = _refiner; Loc.Use(_language); TestFolder.Delete(_root); }

    private sealed class Runtime : IVoiceRuntime
    {
        public int Captures, Disposals;
        public string ModelName => "Synthetic speech model";
        public bool IsPrepared => true;
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("sample-mic", "USB Microphone")];
        public IVoiceCapture CreateCapture() { Captures++; return new Capture(this); }
        public IVoiceTranscriber CreateTranscriber(string distro) => new Transcriber();
        public Task PrepareAsync(string distro, IProgress<string>? progress, CancellationToken cancellation) => Task.CompletedTask;
        private sealed class Capture(Runtime owner) : IVoiceCapture
        {
            public double Level => .6;
            public Task StartAsync(string deviceId, CancellationToken cancellation) => Task.CompletedTask;
            public float[] Snapshot() => [0.2f];
            public Task<float[]> StopAsync(CancellationToken cancellation) => Task.FromResult(Snapshot());
            public ValueTask DisposeAsync() { owner.Disposals++; return ValueTask.CompletedTask; }
        }
        private sealed class Transcriber : IVoiceTranscriber
        {
            public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation) => Task.FromResult("Synthetic transcript");
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
    private static MainViewModel MainVm() { var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/work/atlas" }], VoiceInputDevice = "sample-mic", CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit }); vm.ShowSampleAgents(); return vm; }
    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }

    [Fact]
    public Task OpeningSettingsListsDevicesWithoutOpeningMicrophone() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm(); var window = new SettingsWindow(vm) { SelectedTabIndex = 5 };
        window.Show(); Settle(window); await window.RefreshVoiceDevicesAsync();
        try
        {
            Assert.Equal(0, runtime.Captures); Assert.Contains(vm.VoiceDevices, d => d.Id == "sample-mic");
            Assert.False(vm.VoiceAutoRewrite); Assert.False(vm.VoiceAutoSubmit); Assert.Equal("F8", vm.VoicePushToTalkKey);
            vm.VoiceDevice = vm.VoiceDevices.Single(d => d.Id == "sample-mic"); vm.VoicePushToTalkKey = "F9";
            vm.VoiceAutoSubmit = true; vm.VoiceAutoRewrite = true; vm.Save();
            var saved = ConfigStore.Load(); Assert.Equal("sample-mic", saved.VoiceInputDevice); Assert.Equal("F9", saved.VoicePushToTalkKey); Assert.True(saved.VoiceAutoSubmit);
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task QuestionSettingIsOffByDefaultSavedAndOnlyEnabledWithAiRewrite() => UiSession.RunAsync(() =>
    {
        VoiceServices.Runtime = new Runtime();
        using var vm = MainVm(); var window = new SettingsWindow(vm) { SelectedTabIndex = 5 };
        window.Show(); Settle(window);
        try
        {
            var box = window.FindControl<CheckBox>("VoiceRewriteQuestionsCheckBox")!;
            Assert.False(vm.VoiceRewriteQuestions); Assert.False(vm.VoiceOptions.AllowQuestions); Assert.False(box.IsChecked);
            Assert.False(vm.VoiceAutoRewrite); Assert.False(box.IsEnabled);
            vm.VoiceAutoRewrite = true; Settle(window); Assert.False(box.IsEnabled); // Röstförbättring is still off (#665)
            vm.AssistantVoice = true; Settle(window); Assert.True(box.IsEnabled);
            box.IsChecked = true; Settle(window); Assert.True(vm.VoiceRewriteQuestions); Assert.True(vm.VoiceOptions.AllowQuestions);
            vm.Save(); Assert.True(ConfigStore.Load().VoiceRewriteQuestions);
            File.WriteAllText(ConfigStore.PathOnDisk, "{}"); Assert.False(ConfigStore.Load().VoiceRewriteQuestions);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void TheQuestionRowShowsAboveTheTextAndEnterInTheAnswerFieldAnswers(string language) => UiSession.Run(() =>
    {
        Loc.Use(language);
        var model = new VoicePromptViewModel(null, null, new("sample-mic", "Ubuntu", true, true, "claude", "standard", "", AllowQuestions: true),
            [new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(true))]);
        model.ShowSample(false, question: true);
        var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Settle(window);
        try
        {
            var panel = window.FindControl<Border>("QuestionPanel")!; var text = window.FindControl<TextBox>("PromptText")!;
            Assert.True(panel.IsEffectivelyVisible); Assert.True(panel.Bounds.Bottom <= text.Bounds.Top);
            Assert.Equal(Loc.Get("voice.sample.question"), window.FindControl<SelectableTextBlock>("QuestionText")!.Text);
            Assert.True(window.FindControl<Button>("SendButton")!.IsEnabled); Assert.False(model.HasCountdown);
            Assert.True(window.FindControl<Button>("AnswerButton")!.IsEnabled);
            Assert.Equal(Loc.Get("voice.question.voice"), Avalonia.Automation.AutomationProperties.GetName(window.FindControl<Button>("MicButton")!));
            SaveEvidence(window, $"voice-question-{language}.png");
            var answer = window.FindControl<TextBox>("AnswerText")!; answer.Focus(); Settle(window);
            window.KeyPress(Key.Return, RawInputModifiers.None, PhysicalKey.Enter, null); Settle(window);
            Assert.NotEqual(VoicePromptState.Sending, model.State); Assert.NotEqual(VoicePromptState.Sent, model.State);
            Assert.False(model.HasQuestion); // answered (this sample has no refiner, so the round ends with an error)
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task RecipientContextSettingIsOnByDefaultSavedAndOnlyEnabledWithAiRewrite() => UiSession.RunAsync(() =>
    {
        VoiceServices.Runtime = new Runtime();
        using var vm = MainVm(); var window = new SettingsWindow(vm) { SelectedTabIndex = 5 };
        window.Show(); Settle(window);
        try
        {
            var box = window.FindControl<CheckBox>("VoiceRewriteContextCheckBox")!;
            Assert.True(vm.VoiceRewriteContext); Assert.True(vm.VoiceOptions.SendContext); Assert.True(box.IsChecked);
            Assert.False(vm.VoiceAutoRewrite); Assert.False(box.IsEnabled);
            vm.VoiceAutoRewrite = true; Settle(window); Assert.False(box.IsEnabled); // Röstförbättring is still off (#665)
            vm.AssistantVoice = true; Settle(window); Assert.True(box.IsEnabled);
            box.IsChecked = false; Settle(window); Assert.False(vm.VoiceRewriteContext); Assert.False(vm.VoiceOptions.SendContext);
            vm.Save(); Assert.False(ConfigStore.Load().VoiceRewriteContext);
            File.WriteAllText(ConfigStore.PathOnDisk, "{}"); Assert.True(ConfigStore.Load().VoiceRewriteContext);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
    [Fact]
    public Task MissingSavedDeviceRemainsVisibleAndIsNeverReplaced() => UiSession.RunAsync(async () =>
    {
        VoiceServices.Runtime = new Runtime();
        using var vm = new MainViewModel(new AppConfig { VoiceInputDevice = "disconnected" }); await vm.RefreshVoiceDevicesAsync();
        Assert.Equal("disconnected", vm.VoiceDevice!.Id); Assert.NotEmpty(vm.VoiceDeviceError); Assert.Equal("disconnected", vm.VoiceOptions.Device);
        vm.VoiceDevice = vm.VoiceDevices.Single(d => d.Id == "sample-mic"); Assert.Empty(vm.VoiceDeviceError);
    });
    [Fact]
    public Task EscapeDiscardsAndReturnSendsOnceFromEditablePopup() => UiSession.RunAsync(async () =>
    {
        var sent = 0; var runtime = new Runtime();
        var recipient = new VoiceRecipient("Atlas · Claude", () => true, (_, _) => { sent++; return Task.FromResult(true); });
        var model = new VoicePromptViewModel(runtime, null, new("sample-mic", "Ubuntu", false, false, "claude", "standard", ""), [recipient]);
        var window = new VoicePromptWindow(model) { SentReceiptTime = TimeSpan.Zero }; window.Show(); Settle(window); await model.StopAsync();
        window.FindControl<TextBox>("PromptText")!.Focus();
        window.KeyPress(Key.Return, RawInputModifiers.None, PhysicalKey.Enter, null); Settle(window); await window.Cleanup;
        Assert.Equal(1, sent); Assert.False(window.IsVisible); Assert.Equal(1, runtime.Disposals);
        var cancelled = new VoicePromptViewModel(runtime, null, new("sample-mic", "Ubuntu", false, false, "claude", "standard", ""), [recipient]);
        var other = new VoicePromptWindow(cancelled); other.Show(); Settle(other);
        other.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Settle(other); await other.Cleanup;
        Assert.Equal(1, sent); Assert.False(other.IsVisible); Assert.Equal(2, runtime.Disposals);
    });
    [VoiceFact]
    public void BothMicrophoneButtonsFollowTheRecordingKey() => UiSession.Run(() =>
    {
        VoiceServices.Runtime = new Runtime();
        using var vm = MainVm();
        var main = new MainWindow(vm);
        main.Show();
        try
        {
            void Check(string key)
            {
                Settle(main);
                var button = Assert.Single(main.GetVisualDescendants().OfType<Button>(), b =>
                    b.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(b) == Loc.Get("voice.button"));
                Assert.Single(button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());
                Assert.Equal(key, Assert.Single(button.GetVisualDescendants().OfType<TextBlock>()).Text);
            }
            Check("F8");
            vm.VoicePushToTalkKey = "F12";
            Check("F12");
            var tab = vm.Tabs[0];
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            main.OpenTerminalView(tab);
            Check("F12");
            vm.VoicePushToTalkKey = "F10";
            Check("F10");
        }
        finally { main.Close(); }
    });

    // #606: both header microphone+key buttons match their row neighbours in height, alignment, padding and centering across zoom levels and key widths.
    [VoiceTheory]
    [InlineData(100)]
    [InlineData(75)]
    public void MicrophoneButtonMatchesNeighboursInBothHeadersAt75And100PercentZoom(int zoomPercent) => UiSession.Run(() =>
    {
        VoiceServices.Runtime = new Runtime();
        using var vm = new MainViewModel(new AppConfig
        {
            Tabs = [new() { Name = "Atlas", Directory = "/work/atlas" }],
            VoiceInputDevice = "sample-mic",
            MainZoomPercent = zoomPercent,
            MainZoomAuto = false,
            CheckForUpdates = false,
            CloseButton = CloseButtonPolicy.Exit,
        });
        vm.ShowSampleAgents();
        var main = new MainWindow(vm) { Width = 1200, Height = 700 };
        main.Show();
        try
        {
            static Rect InWindow(Control c, Window w)
            {
                var origin = c.TranslatePoint(default, w)!.Value;
                var end = c.TranslatePoint(new Point(c.Bounds.Width, c.Bounds.Height), w)!.Value;
                return new Rect(origin, end);
            }
            static void AssertSameRow(Control target, Control neighbour, Window w, string label)
            {
                Assert.True(neighbour.IsEffectivelyVisible, $"{label} should be visible");
                Assert.True(Math.Abs(target.Bounds.Height - neighbour.Bounds.Height) < 0.5,
                    $"{label} logical height mismatch: mic={target.Bounds.Height:F2} vs {neighbour.Bounds.Height:F2}");
                var a = InWindow(target, w);
                var b = InWindow(neighbour, w);
                Assert.True(Math.Abs(a.Height - b.Height) < 0.75, $"{label} rendered height mismatch: mic={a.Height:F2} vs {b.Height:F2}");
                Assert.True(Math.Abs(a.Top - b.Top) < 0.75, $"{label} top mismatch: mic={a.Top:F2} vs {b.Top:F2}");
                Assert.True(Math.Abs(a.Bottom - b.Bottom) < 0.75, $"{label} bottom mismatch: mic={a.Bottom:F2} vs {b.Bottom:F2}");
            }
            static void AssertCenteredContent(Button button, string expectedKey)
            {
                var panel = Assert.Single(button.GetVisualDescendants().OfType<StackPanel>());
                var icon = Assert.Single(panel.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());
                var label = Assert.Single(panel.GetVisualDescendants().OfType<TextBlock>());
                Assert.Equal(expectedKey, label.Text);
                Assert.True(icon.Bounds.Width > 0 && icon.Bounds.Height > 0);
                Assert.True(label.Bounds.Width > 0 && label.Bounds.Height > 0);
                var origin = panel.TranslatePoint(default, button)!.Value;
                var leftGap = origin.X;
                var rightGap = button.Bounds.Width - (origin.X + panel.Bounds.Width);
                var topGap = origin.Y;
                var bottomGap = button.Bounds.Height - (origin.Y + panel.Bounds.Height);
                Assert.True(leftGap >= button.Padding.Left - 0.5 && rightGap >= button.Padding.Right - 0.5,
                    $"Content clipped horizontally for {expectedKey}: left={leftGap:F2}, right={rightGap:F2}, padding={button.Padding}");
                Assert.True(topGap >= 0 && bottomGap >= 0,
                    $"Content clipped vertically for {expectedKey}: top={topGap:F2}, bottom={bottomGap:F2}");
                Assert.True(Math.Abs(leftGap - rightGap) <= 1.0,
                    $"Content not horizontally centered for {expectedKey}: left={leftGap:F2}, right={rightGap:F2}");
                Assert.True(Math.Abs(topGap - bottomGap) <= 1.0,
                    $"Content not vertically centered for {expectedKey}: top={topGap:F2}, bottom={bottomGap:F2}");
            }

            // Start page header
            var mainMic = main.FindControl<Button>("MainVoiceButton")!;
            var settings = main.FindControl<Button>("SettingsButton")!;
            var hideToggle = main.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .Single(b => b.Classes.Contains("hide-toggle") && b.Name != "MainMonitorButton");
            var mainFs = main.MainFullScreenToggle;
            mainFs.IsVisible = true;

            double mainWidthF8 = 0, mainWidthF12 = 0;
            foreach (var key in new[] { "F8", "F12" })
            {
                vm.VoicePushToTalkKey = key;
                Settle(main);
                Assert.Equal(settings.Padding.Left, mainMic.Padding.Left);
                Assert.Equal(settings.Padding.Right, mainMic.Padding.Right);
                AssertSameRow(mainMic, settings, main, $"main/{zoomPercent}%/{key}/settings");
                AssertSameRow(mainMic, hideToggle, main, $"main/{zoomPercent}%/{key}/hide");
                AssertSameRow(mainMic, mainFs, main, $"main/{zoomPercent}%/{key}/fullscreen");
                AssertCenteredContent(mainMic, key);
                if (key == "F8") mainWidthF8 = mainMic.Bounds.Width; else mainWidthF12 = mainMic.Bounds.Width;
            }
            Assert.True(mainWidthF12 > mainWidthF8, $"Expected F12 ({mainWidthF12:F2}) to be wider than F8 ({mainWidthF8:F2}) on start page");

            // CLI / terminal view header
            var tab = vm.Tabs[0];
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            main.OpenTerminalView(tab);
            Settle(main);

            var view = main.TerminalViewControl;
            var termMic = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TerminalVoiceButton");
            var layout = view.FindControl<Button>("LayoutButton")!;
            var shortcuts = view.FindControl<Button>("ShortcutsButton")!;
            var termFs = view.FindControl<Button>("FullScreenButton")!;
            var back = view.FindControl<Button>("BackButton")!;
            termFs.IsVisible = true;

            double termWidthF8 = 0, termWidthF12 = 0;
            foreach (var key in new[] { "F8", "F12" })
            {
                vm.VoicePushToTalkKey = key;
                Settle(main);
                Assert.Equal(32, termMic.Bounds.Height, 1);
                Assert.Equal(layout.Padding.Left, termMic.Padding.Left);
                Assert.Equal(layout.Padding.Right, termMic.Padding.Right);
                AssertSameRow(termMic, layout, main, $"terminal/{zoomPercent}%/{key}/layout");
                AssertSameRow(termMic, shortcuts, main, $"terminal/{zoomPercent}%/{key}/shortcuts");
                AssertSameRow(termMic, termFs, main, $"terminal/{zoomPercent}%/{key}/fullscreen");
                AssertSameRow(termMic, back, main, $"terminal/{zoomPercent}%/{key}/back");
                AssertCenteredContent(termMic, key);
                if (key == "F8") termWidthF8 = termMic.Bounds.Width; else termWidthF12 = termMic.Bounds.Width;
            }
            Assert.True(termWidthF12 > termWidthF8, $"Expected F12 ({termWidthF12:F2}) to be wider than F8 ({termWidthF8:F2}) in terminal view");
        }
        finally { main.Close(); }
    });

    [VoiceFact]
    public Task MicrophoneButtonsOpenVoiceByClickAndKeyInBothViews() => UiSession.RunAsync(async () =>
    {
        VoiceServices.Runtime = new Runtime();
        using var vm = MainVm();
        vm.VoicePushToTalkKey = "F12";
        var main = new MainWindow(vm);
        main.Show();
        Settle(main);
        try
        {
            async Task VerifyOpenAndClose(Action trigger)
            {
                trigger();
                Settle(main);
                var popup = Assert.Single(main.OwnedWindows.OfType<VoicePromptWindow>());
                Assert.True(popup.IsVisible);
                popup.Close();
                await popup.Cleanup;
                Settle(main);
                Assert.Empty(main.OwnedWindows.OfType<VoicePromptWindow>());
            }

            // Start page: click + keyboard
            var mainMic = main.FindControl<Button>("MainVoiceButton")!;
            await VerifyOpenAndClose(() => mainMic.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
            await VerifyOpenAndClose(() =>
            {
                main.KeyPress(Key.F12, RawInputModifiers.None, PhysicalKey.F12, null);
                main.KeyRelease(Key.F12, RawInputModifiers.None, PhysicalKey.F12, null);
            });

            // Terminal view: click + keyboard
            var tab = vm.Tabs[0];
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            main.OpenTerminalView(tab);
            Settle(main);

            var termMic = main.TerminalViewControl.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TerminalVoiceButton");
            await VerifyOpenAndClose(() => termMic.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
            await VerifyOpenAndClose(() =>
            {
                main.KeyPress(Key.F12, RawInputModifiers.None, PhysicalKey.F12, null);
                main.KeyRelease(Key.F12, RawInputModifiers.None, PhysicalKey.F12, null);
            });
        }
        finally { main.Close(); }
    });

    [VoiceFact]
    public Task HoldRepeatAndReleaseAcrossPopupCaptureOnlyOnce() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        var main = new MainWindow(MainVm()); main.Show(); Settle(main);
        try
        {
            main.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null); Settle(main);
            var popup = main.OwnedWindows.OfType<VoicePromptWindow>().Single();
            popup.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null); popup.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null); Settle(popup);
            for (var attempt = 0; attempt < 200 && runtime.Captures == 0; attempt++) await Task.Delay(5);
            Assert.Equal(1, runtime.Captures);
            popup.KeyRelease(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null); Settle(popup);
            Assert.Equal(VoicePromptState.Ready, popup.Model.State); Assert.Equal(1, runtime.Disposals);
            popup.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null);
            for (var attempt = 0; attempt < 200 && runtime.Captures < 2; attempt++) await Task.Delay(5);
            await popup.StopForFocusLossAsync(); // The release went to another application.
            Assert.Equal(2, runtime.Disposals);
            popup.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null);
            for (var attempt = 0; attempt < 200 && runtime.Captures < 3; attempt++) await Task.Delay(5);
            Assert.Equal(3, runtime.Captures);
            popup.KeyRelease(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null);
            popup.Close(); await popup.Cleanup;
        }
        finally { main.Close(); }
    });

    [VoiceFact]
    public Task AnInactiveSelectedRowNeverFallsBackToAnotherRecipient() => UiSession.RunAsync(async () =>
    {
        VoiceServices.Runtime = new Runtime();
        using var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas" }, new() { Name = "Boreal" }], VoiceInputDevice = "sample-mic", VoiceAutoSubmit = true });
        var main = new MainWindow(vm); main.Show(); Settle(main);
        try
        {
            var first = main.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("row") && b.DataContext == vm.Tabs[0]);
            first.Focus(); main.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null); Settle(main);
            Assert.Same(vm.Tabs[1], main.VoiceSelected);
            main.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null); Settle(main);
            var popup = main.OwnedWindows.OfType<VoicePromptWindow>().Single();
            await popup.Model.StopAsync();
            Assert.Equal("Boreal", popup.Model.Recipient?.Name);
            Assert.False(popup.Model.CanSend); Assert.False(popup.Model.HasCountdown);
            popup.Close(); await popup.Cleanup;
        }
        finally { main.Close(); }
    });

    [Theory]
    [InlineData("sv", true)][InlineData("sv", false)][InlineData("en", true)][InlineData("en", false)]
    public void NeutralPopupStatesRenderWithoutCapturing(string language, bool listening) => UiSession.Run(() =>
    {
        Loc.Use(language); var runtime = new Runtime();
        var recipient = new VoiceRecipient("Atlas › Review · Codex", () => true, (_, _) => Task.FromResult(true));
        var model = new VoicePromptViewModel(runtime, null, new("sample-mic", "Ubuntu", false, true, "codex", "standard", ""), [recipient]);
        model.ShowSample(listening);
        var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Settle(window);
        try
        {
            Assert.Equal(0, runtime.Captures); Assert.Equal(!listening, model.HasCountdown);
            Assert.All(window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible), b => Assert.True(b.Bounds.Width > 0));
            SaveEvidence(window, $"voice-{(listening ? "listening" : "review")}-{language}.png");
        }
        finally { window.Close(); }
    });
    [Theory]
    [InlineData("sv")][InlineData("en")]
    public Task NeutralSettingsRenderWithoutCapturing(string language) => UiSession.RunAsync(async () =>
    {
        Loc.Use(language); var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm(); var window = new SettingsWindow(vm) { SelectedTabIndex = 5, Height = 760 }; window.Show(); Settle(window); await window.RefreshVoiceDevicesAsync(); Settle(window);
        try { Assert.Equal(0, runtime.Captures); SaveEvidence(window, $"voice-settings-{language}.png"); }
        finally { window.Close(); }
    });
    // #591: the text card's toolbar shows only what can be done now, on one row, and the toggle and split button work from the window.
    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void TheTextToolbarShowsOnlyPossibleActionsOnOneRow(string language) => UiSession.Run(() =>
    {
        Loc.Use(language);
        VoicePromptWindow Open(string section, out VoicePromptViewModel model)
        {
            model = new VoicePromptViewModel(null, null, new("sample-mic", "Ubuntu", false, true, "claude", "standard", "", AllowQuestions: true),
                [new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(true))]);
            model.ShowSample(section);
            var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Settle(window); return window;
        }
        bool Shown(Window w, string name) => w.FindControl<Control>(name)!.IsEffectivelyVisible;
        var review = Open("review", out var reviewed);
        try
        {
            Assert.True(Shown(review, "RefinedBadge")); Assert.True(Shown(review, "VersionToggle")); Assert.True(Shown(review, "RewriteButton"));
            Assert.False(Shown(review, "RewriteMenuButton")); Assert.True(Shown(review, "ClearButton"));
            Assert.Null(review.FindControl<CheckBox>("AutoRewriteCheckBox"));
            Assert.Equal(Loc.Get("voice.clear"), Avalonia.Automation.AutomationProperties.GetName(review.FindControl<Button>("ClearButton")!));
            // Normal text colour after AI (#571's muted colour is gone): the box uses the theme's text colour.
            var text = review.FindControl<TextBox>("PromptText")!;
            Assert.DoesNotContain("refined", text.Classes);
            var tops = new[] { "RefinedBadge", "VersionToggle", "RewriteButton", "ClearButton" }
                .Select(n => review.FindControl<Control>(n)!).Select(c => c.TranslatePoint(new Point(0, c.Bounds.Height / 2), review)!.Value.Y).ToList();
            Assert.True(tops.Max() - tops.Min() < 2, string.Join(", ", tops));
            // The toggle goes both ways from the window.
            review.FindControl<RadioButton>("OriginalVersion")!.IsChecked = true; Settle(review);
            Assert.Equal(Loc.Get("voice.sample.text"), reviewed.Text); Assert.True(reviewed.ShowsOriginal); Assert.False(Shown(review, "RefinedBadge"));
            Assert.Equal(Loc.Get("voice.receipt.original"), review.FindControl<TextBlock>("ReceiptText")!.Text); Assert.True(Shown(review, "ReceiptChip"));
            review.FindControl<RadioButton>("OtherVersion")!.IsChecked = true; Settle(review);
            Assert.Equal(Loc.Get("voice.sample.refined"), reviewed.Text); Assert.True(reviewed.IsRefined); Assert.True(Shown(review, "RefinedBadge"));
            // The split button's menu holds the automatic setting, the same AutoRewrite as the old checkbox.
            Assert.False(reviewed.AutoRewrite);
            var flyout = (MenuFlyout)review.FindControl<SplitButton>("RewriteButton")!.Flyout!;
            var auto = flyout.Items.OfType<MenuItem>().Single();
            Assert.Equal(Loc.Get("voice.autoRewrite.menu"), auto.Header); Assert.Equal(MenuItemToggleType.CheckBox, auto.ToggleType);
            reviewed.AutoRewrite = true; Assert.True(reviewed.AutoRewrite); Assert.Equal(Loc.Get("voice.receipt.autoOn"), reviewed.Receipt);
            SaveEvidence(review, $"voice-toolbar-{language}.png");
        }
        finally { review.Close(); }
        var ready = Open("ready", out _);
        try
        {
            Assert.False(Shown(ready, "RefinedBadge")); Assert.False(Shown(ready, "VersionToggle")); Assert.False(Shown(ready, "RewriteButton"));
            Assert.True(Shown(ready, "RewriteMenuButton")); Assert.False(Shown(ready, "ClearButton"));
        }
        finally { ready.Close(); }
        var listening = Open("listening", out _);
        try
        {
            foreach (var name in new[] { "RefinedBadge", "VersionToggle", "RewriteButton", "RewriteMenuButton", "ClearButton" }) Assert.False(Shown(listening, name), name);
        }
        finally { listening.Close(); }
        var question = Open("question", out var asked);
        try
        {
            // The question is a bubble at the top of the text card, above the text.
            var panel = question.FindControl<Border>("QuestionPanel")!; var card = question.FindControl<Border>("TextCard")!;
            Assert.Contains(card, panel.GetVisualAncestors()); Assert.True(Shown(question, "SkipQuestionButton"));
            Assert.Contains("link", question.FindControl<Button>("SkipQuestionButton")!.Classes);
            Assert.False(Shown(question, "RewriteButton")); Assert.True(Shown(question, "RewriteMenuButton"));
        }
        finally { question.Close(); }
    });
    // #590: every voice-area state renders in one card of the same height, with the tone class, the button's name and no clipping.
    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void EveryVoiceAreaStateKeepsTheCardHeightAndNamesTheButton(string language) => UiSession.Run(() =>
    {
        Loc.Use(language);
        var heights = new Dictionary<string, double>();
        foreach (var section in VoicePromptViewModel.SampleSections)
        {
            var model = new VoicePromptViewModel(null, null, new("sample-mic", "Ubuntu", true, true, "claude", "standard", "", AllowQuestions: true, PushToTalkKey: "F9"),
                [new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(true), "claude")]);
            model.ShowSample(section);
            var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Settle(window);
            try
            {
                var card = window.FindControl<Panel>("VoiceCard")!; var mic = window.FindControl<Button>("MicButton")!;
                heights[section] = card.Bounds.Height;
                Assert.Contains(model.Tone.ToString().ToLowerInvariant(), card.Classes);
                Assert.Equal(model.MicName, Avalonia.Automation.AutomationProperties.GetName(mic));
                Assert.Equal(Loc.Get("voice.local"), Avalonia.Automation.AutomationProperties.GetHelpText(mic));
                Assert.Equal(model.CanUseMic, mic.IsEnabled);
                Assert.Equal(model.Status, window.FindControl<TextBlock>("VoiceHeading")!.Text);
                Assert.Equal(Avalonia.Automation.AutomationLiveSetting.Polite, Avalonia.Automation.AutomationProperties.GetLiveSetting(window.FindControl<TextBlock>("VoiceHeading")!));
                Assert.Equal(model.IsListening, window.FindControl<Border>("RecordingTimer")!.IsEffectivelyVisible);
                Assert.Equal(model.HasQuote, window.FindControl<Border>("CorrectionQuote")!.IsEffectivelyVisible);
                // The detail line names the chosen push-to-talk key wherever the key does something.
                if (section is "ready" or "text" or "done" or "review" or "listening" or "correction" or "question")
                    Assert.Contains("F9", window.FindControl<TextBlock>("VoiceDetail")!.Text);
                // The title and the compact recipient share the first row; the old subtitle and status line are gone.
                var header = window.FindControl<Grid>("HeaderRow")!; var recipients = window.FindControl<ComboBox>("RecipientsBox")!;
                Assert.True(recipients.TranslatePoint(default, header)!.Value.Y < header.Bounds.Height);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Loc.Get("voice.local"));
                Assert.True(card.Bounds.Bottom <= window.FindControl<TextBox>("PromptText")!.TranslatePoint(default, card.Parent as Visual ?? card)!.Value.Y + 1);
                SaveEvidence(window, $"voice-area-{section}-{language}.png");
            }
            finally { window.Close(); }
        }
        var normal = heights["ready"];
        Assert.All(heights.Where(h => h.Key != "error"), h => Assert.True(Math.Abs(h.Value - normal) < 0.5, $"{h.Key}: {h.Value} vs {normal}"));
        Assert.InRange(heights["error"], normal - 0.5, normal + 20);
    });
    [Fact]
    public Task TheMicrophoneButtonStopsTheRecordingThatOpeningStarted() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime();
        var model = new VoicePromptViewModel(runtime, null, new("sample-mic", "Ubuntu", false, false, "claude", "standard", ""), [new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(true))]);
        var window = new VoicePromptWindow(model); window.Show(); Settle(window);
        try
        {
            for (var attempt = 0; attempt < 200 && !model.IsListening; attempt++) { await Task.Delay(5); Settle(window); }
            var mic = window.FindControl<Button>("MicButton")!;
            Assert.True(model.IsListening); Assert.Equal(Loc.Get("voice.stop"), Avalonia.Automation.AutomationProperties.GetName(mic));
            Assert.Contains("recording", window.FindControl<Panel>("VoiceCard")!.Classes);
            mic.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await model.StopAsync(); Settle(window);
            Assert.Equal(VoicePromptState.Ready, model.State); Assert.Equal("Synthetic transcript", model.Text);
            Assert.Equal(Loc.Get("voice.correction.again"), Avalonia.Automation.AutomationProperties.GetName(mic));
            Assert.Contains("done", window.FindControl<Panel>("VoiceCard")!.Classes);
            mic.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (var attempt = 0; attempt < 200 && runtime.Captures < 2; attempt++) await Task.Delay(5);
            Assert.Equal(2, runtime.Captures); Assert.True(model.HasCorrection);
        }
        finally { window.Close(); await window.Cleanup; }
    });
    [Fact]
    public void ThePushToTalkKeyReachesTheVoiceWindow()
    {
        using var vm = MainVm(); Assert.Equal("F8", vm.VoiceOptions.PushToTalkKey);
        vm.VoicePushToTalkKey = "F10"; Assert.Equal("F10", vm.VoiceOptions.PushToTalkKey);
    }
    // #592: after a successful send the window shows "Skickat till …" with a check for a moment, then closes; a failed send keeps it.
    [Fact]
    public Task ASuccessfulSendShowsAReceiptBeforeTheWindowClosesAndAFailureKeepsIt() => UiSession.RunAsync(async () =>
    {
        var ok = true; var runtime = new Runtime();
        var recipient = new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(ok));
        var model = new VoicePromptViewModel(runtime, null, new("sample-mic", "Ubuntu", false, false, "claude", "standard", ""), [recipient]);
        var window = new VoicePromptWindow(model) { SentReceiptTime = TimeSpan.FromMilliseconds(400) }; window.Show(); Settle(window); await model.StopAsync(); Settle(window);
        try
        {
            Assert.True(await model.SendAsync()); Settle(window);
            Assert.True(window.IsVisible); Assert.Equal(VoicePromptState.Sent, model.State);
            Assert.Equal(Loc.Format("voice.sent.to", "Atlas"), window.FindControl<TextBlock>("VoiceHeading")!.Text);
            Assert.Equal(Loc.Get("voice.sentButton"), window.FindControl<TextBlock>("SendLabel")!.Text);
            Assert.True(model.ShowsDoneMark); Assert.Contains("done", window.FindControl<Panel>("VoiceCard")!.Classes);
            Assert.Contains("sent", window.FindControl<Button>("SendButton")!.Classes);
            for (var attempt = 0; attempt < 300 && window.IsVisible; attempt++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
            Assert.False(window.IsVisible); await window.Cleanup;
        }
        finally { window.Close(); }
        ok = false;
        var failing = new VoicePromptViewModel(new Runtime(), null, new("sample-mic", "Ubuntu", false, false, "claude", "standard", ""), [recipient]);
        var kept = new VoicePromptWindow(failing) { SentReceiptTime = TimeSpan.FromMilliseconds(10) }; kept.Show(); Settle(kept); await failing.StopAsync();
        try
        {
            Assert.False(await failing.SendAsync()); await Task.Delay(50); Settle(kept);
            Assert.True(kept.IsVisible); Assert.Contains("error", kept.FindControl<Panel>("VoiceCard")!.Classes);
            Assert.Equal(Loc.Get("voice.error.title.send"), kept.FindControl<TextBlock>("VoiceHeading")!.Text);
        }
        finally { kept.Close(); await kept.Cleanup; }
    });
    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void TheFooterHasKeyHintsADiscreetCancelAndOnePrimarySend(string language) => UiSession.Run(() =>
    {
        Loc.Use(language);
        foreach (var section in new[] { "ready", "review", "countdown", "listening", "question" })
        {
            var model = new VoicePromptViewModel(null, null, new("sample-mic", "Ubuntu", true, true, "claude", "standard", "", AllowQuestions: true, PushToTalkKey: "F10"),
                [new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(true))]);
            model.ShowSample(section);
            var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Settle(window);
            try
            {
                var hints = window.FindControl<TextBlock>("KeyHintsText")!; var send = window.FindControl<Button>("SendButton")!;
                Assert.Equal(model.KeyHints, hints.Text);
                if (model.HasCountdown) Assert.Equal(Loc.Get("voice.hints.countdown"), hints.Text); else Assert.Contains("F10", hints.Text);
                Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("primary") && b.IsEffectivelyVisible);
                Assert.Contains("voice-cancel", window.FindControl<Button>("CancelButton")!.Classes);
                Assert.Equal(model.CanSend, send.IsEnabled);
                if (section == "ready") Assert.Equal(Loc.Get("voice.send"), window.FindControl<TextBlock>("SendLabel")!.Text);
                // The fill is a render transform: Skicka keeps its size whatever the countdown shows.
                var fill = window.FindControl<Border>("CountdownFill")!;
                Assert.Equal(model.HasCountdown, fill.IsEffectivelyVisible);
                if (section == "countdown") Assert.Equal(0.4, model.CountdownProgress);
                Assert.True(send.Bounds.Width >= 148);
                SaveEvidence(window, $"voice-footer-{section}-{language}.png");
            }
            finally { window.Close(); }
        }
    });
    private static void SaveEvidence(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_EVIDENCE") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1); Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame); frame.Save(Path.Combine(directory, name));
    }
}
