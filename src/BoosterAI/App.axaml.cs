using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Markup.Xaml;

namespace BoosterAI;

public partial class App : Application
{
    private readonly AppConfig _config = ConfigStore.Load();

    public AppConfig Config => _config;

    public override void Initialize()
    {
        // The language must be set before any XAML (and its {local:T} texts) loads.
        Loc.Init(_config.Language);
        AvaloniaXamlLoader.Load(this);
        ApplyTheme();
        FirstClick.Install();
    }

    /// <summary>Maps the config value to a theme variant: light, dark, anything else (auto, missing, unknown) follows the system.</summary>
    public static Avalonia.Styling.ThemeVariant ThemeFor(string? value) => value switch
    {
        "light" => Avalonia.Styling.ThemeVariant.Light,
        "dark" => Avalonia.Styling.ThemeVariant.Dark,
        _ => Avalonia.Styling.ThemeVariant.Default,
    };

    /// <summary>The value after --theme on the command line, or null when the flag is absent.</summary>
    public static string? ThemeArg(string[] args)
    {
        var i = Array.IndexOf(args, "--theme");
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>The effective theme: a --theme light|dark flag wins over the config's AppTheme.</summary>
    public static Avalonia.Styling.ThemeVariant ResolveTheme(string[] args, string? configValue) =>
        ThemeArg(args) is "light" or "dark" ? ThemeFor(ThemeArg(args)) : ThemeFor(configValue);

    /// <summary>Applies the effective theme to the whole application, so every open window follows at once.</summary>
    public void ApplyTheme() =>
        RequestedThemeVariant = ResolveTheme(Environment.GetCommandLineArgs(), _config.AppTheme);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime setup && !Screenshot.Active && Program.Setup != SetupMode.None)
        {
            setup.ShutdownMode = ShutdownMode.OnMainWindowClose;
            setup.MainWindow = Program.Setup == SetupMode.Install ? CreateWizard() : CreateUninstall();
            base.OnFrameworkInitializationCompleted();
            return;
        }
        // --screenshot builds its window itself (Screenshot.Run), headless and never shown.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && !Screenshot.Active)
        {
            // A minimized or tray-hidden window keeps the app running; closing it (with Minimize to tray off), or Quit in the tray, ends it.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var vm = new MainViewModel(_config) { Sound = new SystemSoundPlayer() };
            // Every dialog follows the main window's zoom level and its keys (#304).
            WindowZoomState.App = vm.WindowZoom;
            // #746: every Issueflow pane opens with the zoom and page the last one was left with.
            IssueflowViewState.Current = vm.IssueflowView;
            // Model lists from the agent CLIs (#265): cached, refreshed at most daily, never blocks the UI.
            void RefreshModels() => _ = ModelDiscovery.RefreshAsync(_config.WslDistro, [.. Accounts.For(_config, "claude").Select(a => a.Directory)],
                () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { foreach (var t in vm.Tabs) t.RaiseModels(); vm.CheckModelUpgrades(); }));
            RefreshModels();
            // #779: tabs on an older model of a family the agent has a newer one of; checked again when the lists change.
            vm.CheckModelUpgrades();
            // The app may run for days (tray): check again every 6 h; RefreshAsync itself keeps to 24 h.
            var modelTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(6) };
            modelTimer.Tick += (_, _) => RefreshModels();
            modelTimer.Start();
            var main = new MainWindow(vm, background: desktop.Args?.Contains("--background") == true);
            if (OperatingSystem.IsWindows())
            {
                var credentials = IssueflowCredentials.Current;
                void RefreshIssueflow()
                {
                    // Invalidate every open pane before a replacement account can sign in.
                    main.SetIssueflowEnabled(false);
                    // #759: the kept pane page belongs to the old account; the next pane starts a new one.
                    IssueflowBrowser.Pane.Close();
                    vm.IssueflowAccountChanged();
                    IssueListWindow.ReloadOpen();
                    if (credentials.IsValidated) main.SetIssueflowEnabled(true);
                    PreloadIssueflow();
                }
                // #766: the dashboard loads hidden, so its notifications come without a pane; a page that failed is tried again later.
                void PreloadIssueflow()
                {
                    if (vm.IssueflowNotices && credentials.IsValidated) IssueflowBrowser.Pane.Preload();
                }
                IssueflowBrowser.CatchesNotices = () => vm.IssueflowNotices;
                IssueflowBrowser.Notified += vm.ReceiveIssueflowNotice;
                vm.IssueflowNoticesChanged += PreloadIssueflow;
                var preload = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
                preload.Tick += (_, _) => PreloadIssueflow();
                preload.Start();
                credentials.Changed += RefreshIssueflow;
                main.Closed += (_, _) =>
                {
                    credentials.Changed -= RefreshIssueflow;
                    IssueflowBrowser.Notified -= vm.ReceiveIssueflowNotice;
                    preload.Stop();
                };
                _ = credentials.InitializeAsync();
            }
            AttachVoicePreparationShutdown(main, vm);
            _ = vm.StartVoiceWarmupAsync();
            main.RememberSize();
            if (OperatingSystem.IsWindows())
                Win32Properties.AddWndProcHookCallback(main, (nint hwnd, uint message, nint command, nint lParam, ref bool handled) =>
                {
                    handled = RestoreWindowFromSystemCommand(main, message, command);
                    return 0;
                });
            desktop.MainWindow = main;
            // Queue early requests until the window has opened, including the initial background hide.
            UiWatchdog? watchdog = null;
            main.Opened += (_, _) =>
            {
                // #612: from the first shown frame on, UI-thread delays over 250 ms go to ui-responsiveness.log next to config.json.
                watchdog ??= UiWatchdog.StartForApp();
                Program.Instance?.RegisterActivation(() => Avalonia.Threading.Dispatcher.UIThread.Post(() => Restore(main)));
                // A status channel notification's click (#249) opens the question after the window is shown.
                Program.Instance?.RegisterQuestion(() => Avalonia.Threading.Dispatcher.UIThread.Post(main.OpenLatestQuestion));
            };
            Launcher.RestoreZoomOnStartup(_config.ZoomPercent);
            if (OperatingSystem.IsWindows()) Installer.RefreshUninstallEntry();
            vm.Update.Start();
            vm.SystemUpdate.Start();
            vm.FindRunningTabs();
            MacShellPath.Warm();
            vm.StartSetupChecks();
            vm.RecoverBoosts();
            vm.Optimization.StartMemoryMonitoring();
            // The ghost window (#393): exiting never shows a terminal window. An update restart leaves the running tabs' windows hidden
            // for the next instance, which takes them over; Exit closed the tabs and their windows before getting here.
            // Closed panes end their shells in the background (#506); exit joins them and kills what is left.
            desktop.Exit += (_, _) => { watchdog?.Dispose(); vm.ReleaseBoosts(); vm.Optimization.StopMemoryMonitoring(); vm.TerminalHider.Release(); vm.UsageHistory.Flush(); vm.LimitAnim.Flush(); PaneShellSession.CloseAll(); if (OperatingSystem.IsWindows()) IssueflowBrowser.Pane.Close(); };
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The setup wizard for this user (#131), prefilled from the config on disk; also used by --screenshot.</summary>
    public InstallWizardWindow CreateWizard(InstallPlan? plan = null, bool? installed = null)
    {
        plan ??= Installer.CurrentPlan();
        var vm = new InstallWizardViewModel(plan, ConfigStore.TryRead(), installed ?? File.Exists(plan.Exe),
            Screenshot.Active ? _ => { } : id => RequestedThemeVariant = ThemeFor(id));
        // The agents' installed state comes from the same shell check as the main window's; screenshots set a synthetic one.
        if (!Screenshot.Active)
        {
            var distro = ConfigStore.TryRead()?.WslDistro ?? new AppConfig().WslDistro;
            _ = vm.DetectAsync(() => Prerequisites.Detect(distro));
        }
        return new InstallWizardWindow(vm);
    }

    /// <summary>The --uninstall confirmation; confirming removes the install and ends the app.</summary>
    private static Window CreateUninstall()
    {
        var plan = Installer.CurrentPlan();
        var confirm = ConfirmSetupWindow.Uninstall(plan);
        confirm.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        confirm.Closed += (_, _) =>
        {
            if (!confirm.Confirmed || !OperatingSystem.IsWindows()) return;
            var problems = Installer.Uninstall(plan);
            if (problems.Count == 0) return;
            try { File.AppendAllText(ConfigStore.FileNextToConfig("uninstall.log"),
                DateTime.Now.ToString("o") + " " + string.Join("; ", problems) + Environment.NewLine); }
            catch (Exception) { }
        };
        return confirm;
    }

    private TrayIcon? _tray;

    /// <summary>Shows the tray icon that brings <paramref name="window"/> back; false if there is none.</summary>
    public bool ShowTray(Window window)
    {
        try
        {
            if (_tray is null)
            {
                using var icon = AssetLoader.Open(new Uri("avares://BoosterAI/Assets/boosterai.ico"));
                var show = new NativeMenuItem(Loc.Get("tray.show"));
                var quit = new NativeMenuItem(Loc.Get("tray.quit"));
                _tray = new TrayIcon { Icon = new WindowIcon(icon), ToolTipText = Loc.Get("tray.tip"), Menu = [show, quit] };
                _tray.Clicked += (_, _) => Restore(window);
                show.Click += (_, _) => Restore(window);
                quit.Click += (_, _) => Quit();
                TrayIcon.SetIcons(this, [_tray]);
            }
            _tray.IsVisible = true;
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Set by a confirmed Quit so the close it causes is not turned into hide-to-tray or asked again.</summary>
    public static bool QuitRequested { get; private set; }

    /// <summary>The tray's Quit (#393): asks first while tabs are open, like the close button (<see cref="MainWindow.RequestExit"/>).</summary>
    private void Quit()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow main }) main.RequestExit();
        else Shutdown();
    }

    /// <summary>Ends BoosterAI without another question (the answer was given, or nothing needed one).</summary>
    internal void Shutdown()
    {
        QuitRequested = true;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
    }

    internal static bool RestoreWindowFromSystemCommand(MainWindow window, uint message, nint command)
    {
        const uint wmSysCommand = 0x0112;
        const int commandMask = 0xFFF0;
        const int scRestore = 0xF120;
        if (message != wmSysCommand || (command & commandMask) != scRestore
            || window.IsVisible && window.WindowState != WindowState.Minimized) return false;

        // Native restore can show an HWND without applying the app's saved mode.
        // Restore through Avalonia after the window procedure returns.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (window.PlatformImpl is not null && (!window.IsVisible || window.WindowState == WindowState.Minimized))
                Restore(window);
        });
        return true;
    }

    internal static void Restore(Window window)
    {
        window.ShowActivated = true;
        if (window is MainWindow main) main.ShowRestored();
        else
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Show();
        }
        window.Activate();
    }
}
