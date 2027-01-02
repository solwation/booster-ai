using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoosterAI;

/// <summary>One terminal tab: where it opens and which AI CLI starts in it.</summary>
public sealed class TabConfig
{
    /// <summary>Stable tab identity, also written into session metadata; old files acquire it on save.</summary>
    public string Id { get; set; } = "";
    /// <summary>Extra tabs sharing this project's directory, saved in launch order. Only one child level is supported.</summary>
    public List<TabConfig> SubTabs { get; set; } = [];
    public bool Expanded { get; set; }
    public string Name { get; set; } = Loc.Get("tab.newName");
    /// <summary>Position in the colour theme; -1 in files from before themes (derived from Color).</summary>
    public int ColorIndex { get; set; } = -1;
    /// <summary>The resolved colour, written for readability and used by the launcher. Empty in a hand-written
    /// config without one: the tab then takes the next palette colour (#152), as a newly added project does.</summary>
    public string Color { get; set; } = "";
    /// <summary>Linux path: inside WSL on Windows, local on Linux.</summary>
    public string Directory { get; set; } = "~";
    public bool Enabled { get; set; } = true;
    public string Llm { get; set; } = Catalog.DefaultLlm;
    public string Model { get; set; } = Catalog.StandardModel;
    /// <summary>Reasoning/effort level for agents that support it (#594); "standard" omits the CLI flag.</summary>
    public string Effort { get; set; } = Catalog.StandardEffort;
    /// <summary>
    /// The Claude advisor a launch passes, resolved per launch from <see cref="AppConfig.ClaudeAdvisor"/> (#303) like
    /// <see cref="CompactTokens"/>; null (Off) in config.json, where an old per-project value (#170) is only read by the one-time
    /// migration and never written again. Written into a launched tab's session metadata, so a recovered tab compares with it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Advisor { get; set; }
    /// <summary>Start with <c>/orkester</c> (#152); the start command list's orchestra entry (#255). Wins over <see cref="Command"/>.</summary>
    public bool Orkester { get; set; }
    /// <summary>
    /// The command the tab starts with when <see cref="Orkester"/> is off (#255), exactly as typed ("/deploy", "$release-notes");
    /// empty for no command.
    /// </summary>
    public string Command { get; set; } = "";
    /// <summary>Optional arguments after the start command (the orchestra's or <see cref="Command"/>), one line.</summary>
    public string CommandArgs { get; set; } = "";
    /// <summary>Run the start command once non-interactively, then leave a shell (#255: any command). Ignored without one.</summary>
    public bool NonInteractive { get; set; }
    /// <summary>A one-off tab's own bash command instead of a CLI (the setup installs, #74); never saved.</summary>
    [JsonIgnore]
    public string? Script { get; set; }
    /// <summary>The first prompt of this one start when the launch gives none (#378: the context Close all saved); never saved.</summary>
    [JsonIgnore]
    public string? Prompt { get; set; }
    /// <summary>Exact conversation captured before a maintenance restart; session metadata only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResumeSession { get; set; }
    /// <summary>The tab's account (<see cref="AgentAccount.Id"/>, #186); empty for the agent's default account.</summary>
    public string Account { get; set; } = "";
    /// <summary>
    /// The model last used on this tab per agent (#257), key <c>agent</c> or <c>agent/accountId</c> for a non-default account, so
    /// switching the agent back restores it. Includes a level in the model id. Null until the tab has switched agent or account.
    /// Entries the agent no longer offers are ignored when read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ModelMemory { get; set; }
    /// <summary>
    /// The effort level last used on this tab per agent and account (#594), keyed like <see cref="ModelMemory"/>.
    /// Null until the tab has changed effort or switched agent/account.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? EffortMemory { get; set; }
    /// <summary>
    /// The account's configuration directory, resolved per launch like <see cref="CompactTokens"/>; null for the default
    /// account. Never written to config.json (the project's copy is null), only into a launched tab's session metadata,
    /// so a recovered tab restarts with the directory it ran with.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountDirectory { get; set; }
    /// <summary>Resolved per-launch auto-compaction value; never changes CLI config.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CompactTokens { get; set; }
}

public sealed class AppConfig
{
    // Voice capture is explicit; automatic rewriting and submission are opt-in.
    public string VoiceInputDevice { get; set; } = "";
    public string VoicePushToTalkKey { get; set; } = "F8";
    /// <summary>
    /// Explicit local Swedish speech model choice: "base", "small" or "medium" (#605). Empty means never chosen (#611):
    /// the effective model is then resolved at runtime (installed Base for legacy installs, otherwise Small).
    /// </summary>
    public string VoiceSpeechModel { get; set; } = "";
    /// <summary>
    /// True once the user picked or approved a speech model (#611). v0.113.0 stored "small" for everyone, so the id alone
    /// proves nothing; only this flag makes it an explicit choice.
    /// </summary>
    public bool VoiceSpeechModelChosen { get; set; } = false;
    public bool VoiceKeepModelWarm { get; set; } = true;
    /// <summary>Voice improvement (<see cref="AssistantVoice"/>) runs on its own after each recording, not only with Förbättra.</summary>
    public bool VoiceAutoRewrite { get; set; } = false;
    // The rewrite gets trimmed background from the recipient tab (#567).
    public bool VoiceRewriteContext { get; set; } = true;
    // The rewrite may ask one clarifying question at a time, at most three (#568). Off keeps one plain rewrite.
    public bool VoiceRewriteQuestions { get; set; } = false;
    public bool VoiceAutoSubmit { get; set; } = false;

    // The AI assistant (#665): one agent, model and account (Settings → AI assistance) for the functions that use it.
    // Before #665 they were VoiceRewriteAgent/-Model/-Account, read once by ConfigStore.Parse and dropped at the next save.
    /// <summary>The assistant's agent: "claude" or "codex".</summary>
    public string AssistantAgent { get; set; } = "claude";
    public string AssistantModel { get; set; } = Catalog.StandardModel;
    /// <summary>The assistant's account (<see cref="AgentAccount.Id"/>); empty for the agent's default account.</summary>
    public string AssistantAccount { get; set; } = "";
    /// <summary>The assistant's effort level (#670) for an agent that supports one; "standard" keeps each agent's own default.</summary>
    public string AssistantEffort { get; set; } = Catalog.StandardEffort;
    /// <summary>Röstförbättring: dictated text can be improved by the assistant in the voice popup. Off by default.</summary>
    public bool AssistantVoice { get; set; } = false;
    /// <summary>AI-övervakning (#666): the assistant summarizes the open tabs and flags what needs the user. Off by default.</summary>
    public bool AssistantMonitor { get; set; } = false;
    /// <summary>A new AI monitoring summary shows as a notice by itself (#678); off, only the summary button shows it. The key is the former summary line's.</summary>
    public bool AssistantMonitorLine { get; set; } = true;
    /// <summary>The AI summary also gets the tabs' issues, comments and Issueflow's notifications (#768), with Issueflow's token only.</summary>
    public bool AssistantMonitorIssues { get; set; } = true;
    public bool AssistantReadAloud { get; set; }
    /// <summary>Read-aloud muted from the AI summary in the status strip (#732): Settings' read-aloud, voice and volume are kept, nothing is spoken until unmuted.</summary>
    public bool AssistantSpeechMuted { get; set; }
    /// <summary>Read-aloud volume in percent, independent of sound effects. 100 preserves the original audio.</summary>
    public int AssistantSpeechVolume { get; set; } = 100;
    /// <summary>The voice language of read-aloud (#700): "auto" (default, #704) follows each message's own language, or "sv"/"en".</summary>
    public string AssistantSpeechLanguage { get; set; } = AutoSpeechLanguage;
    /// <summary>The user changed the speech language in Settings. Written since #704, when auto became the default: a config without
    /// the key is older and gets auto once (<see cref="ConfigStore.Parse"/>).</summary>
    public bool AssistantSpeechLanguageChosen { get; set; }
    public const string AutoSpeechLanguage = "auto";
    /// <summary>Read-aloud voice source (#706): "embedded" (default) or "system".</summary>
    public string AssistantSpeechSource { get; set; } = EmbeddedSpeechVoices.Embedded;
    public string AssistantSpeechGender { get; set; } = "default";
    /// <summary>The interval choices of <see cref="AssistantMonitorMinutes"/>.</summary>
    public static readonly int[] MonitorMinuteChoices = [5, 10, 15, 30, 60];
    private int _assistantMonitorMinutes = 10;
    /// <summary>How often AI monitoring runs while some tab works, in minutes (10 by default); other values become the default.</summary>
    public int AssistantMonitorMinutes { get => _assistantMonitorMinutes; set => _assistantMonitorMinutes = MonitorMinuteChoices.Contains(value) ? value : 10; }
    private int _voiceAutoSubmitSeconds = VoiceAutoSubmitDelay.DefaultSeconds;
    public int VoiceAutoSubmitSeconds { get => _voiceAutoSubmitSeconds; set => _voiceAutoSubmitSeconds = VoiceAutoSubmitDelay.Normalize(value); }

    public List<AutoCompactSetting> AutoCompactSettings { get; set; } = [];
    /// <summary>Off uses CLI defaults, Auto uses known capacity, Manual uses saved per-model values.</summary>
    public string AutoCompactMode { get; set; } = AutoCompactPolicy.Off;
    public List<TabConfig> Tabs { get; set; } = new();
    /// <summary>Extra accounts per agent (#186); the default account of every agent is implicit and never listed.</summary>
    public List<AgentAccount> Accounts { get; set; } = [];
    /// <summary>Own display names for the default accounts (#192), by agent; an agent without an entry shows the localized "Standard".</summary>
    public Dictionary<string, string> DefaultAccountNames { get; set; } = [];
    /// <summary>Windows only: the WSL distribution the tabs run in.</summary>
    public string WslDistro { get; set; } = "Ubuntu";
    /// <summary>Linux only: terminal to use, or "auto".</summary>
    public string LinuxTerminal { get; set; } = "auto";
    /// <summary>Name of the tab colour theme, see Catalog.Themes.</summary>
    public string ColorTheme { get; set; } = "Standard";
    /// <summary>UI language: "auto" (follow the OS), "sv" or "en". Applied at startup.</summary>
    public string Language { get; set; } = Loc.Auto;
    /// <summary>App appearance: "auto" (follow the system), "light" or "dark". Applied live. Not the tab colour themes.</summary>
    public string AppTheme { get; set; } = "auto";
    /// <summary>What the window does after Start: "keep" (stays open, default), "minimize" or "close", see <see cref="AfterLaunchPolicy"/>.
    /// An old config with <c>"CloseAfterLaunch": true</c> and no value here reads as "close" (<see cref="ConfigStore.Parse"/>).</summary>
    public string AfterLaunch { get; set; } = AfterLaunchPolicy.Keep;
    /// <summary>
    /// What the user's close (X, Alt+F4) does (#657): "exit", "minimize" (to the taskbar) or "tray" (hide in the notification
    /// area, Windows; Minimize hides there too), see <see cref="CloseButtonPolicy"/>. Empty (the default, also for an unknown
    /// value) means the platform default, resolved when used: "minimize" on Windows, "exit" on Linux and macOS. So a config
    /// never stores a platform's default by itself. An old config with the checkbox <c>"MinimizeToTray"</c> and no value here
    /// reads false on Windows as "exit" and everything else as empty (<see cref="CloseButtonPolicy.Migrate"/>).
    /// </summary>
    public string CloseButton { get; set; } = "";
    /// <summary>True once the one-time notification "BoosterAI körs i meddelandefältet" was shown after the window first hid in the tray (#657).</summary>
    public bool TrayNoticeShown { get; set; }
    /// <summary>System notification when a watched tab closes, fails to start or its CLI fails.</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>With <see cref="Notifications"/>: notify once per permission prompt an agent waits on (#295). On by default.</summary>
    public bool ApprovalNotifications { get; set; } = true;
    /// <summary>With <see cref="Notifications"/>: notify when a tab went from working to idle with nothing left to do (#620). On by default.</summary>
    public bool IdleNotifications { get; set; } = true;
    /// <summary>Short, quiet sound effects for finished/waiting and failed tabs and for low quota and quota back (#240). Independent of <see cref="Notifications"/>.</summary>
    public bool SoundEffects { get; set; } = true;
    /// <summary>With <see cref="SoundEffects"/>: a sound when an agent asks a question through the status channel (#564). On by default.</summary>
    public bool QuestionSound { get; set; } = true;
    /// <summary>Volume of all sound effects in percent, 0 (silent) to 100 (#564).</summary>
    public int SoundVolume { get; set; } = 100;
    /// <summary>Warn in the main window when a plan window (5 h or week) of an agent passes <see cref="QuotaWarnUsed"/> % used (#211, #369). On by default, like Notifications: a quiet, non-modal bar.</summary>
    public bool QuotaWarn { get; set; } = true;
    /// <summary>Legacy (#369): the remaining share (percent) under which <see cref="QuotaWarn"/> warned; still read while <see cref="QuotaWarnUsedPercent"/> is unset. Clamped to QuotaWarnings.MinPercent..MaxPercent.</summary>
    public int QuotaWarnPercent { get; set; } = QuotaWarnings.DefaultPercent;
    /// <summary>
    /// The same threshold as a used share (#369), what the settings show. Null until chosen: <see cref="QuotaWarnUsed"/> then
    /// derives it from the saved <see cref="QuotaWarnPercent"/> (100 − x), so an old config warns at the same point.
    /// </summary>
    public int? QuotaWarnUsedPercent { get; set; }
    /// <summary>The warning threshold as a used share (#369), migrated from <see cref="QuotaWarnPercent"/> while unset.</summary>
    public int QuotaWarnUsed() => QuotaWarnings.NormalizeUsed(QuotaWarnUsedPercent ?? 100 - QuotaWarnPercent);
    /// <summary>
    /// Ask the running agents of an account to save their state when a plan window (5 h or week) has <see cref="QuotaSaveNoticeUsed"/> %
    /// or more used (#275, #369): a short note through the tab status channel, once per account and window. On by default.
    /// </summary>
    public bool QuotaSaveNotice { get; set; } = true;
    /// <summary>Legacy (#369): the remaining share (percent) at or under which <see cref="QuotaSaveNotice"/> sent; still read while <see cref="QuotaSaveNoticeUsedPercent"/> is unset. Clamped to QuotaWarnings.MinPercent..MaxPercent.</summary>
    public int QuotaSaveNoticePercent { get; set; } = QuotaSaveNotices.DefaultPercent;
    /// <summary>The save-notice threshold as a used share (#369); null until chosen, then see <see cref="QuotaSaveNoticeUsed"/>.</summary>
    public int? QuotaSaveNoticeUsedPercent { get; set; }
    /// <summary>The save-notice threshold as a used share (#369), migrated from <see cref="QuotaSaveNoticePercent"/> while unset.</summary>
    public int QuotaSaveNoticeUsed() => QuotaWarnings.NormalizeUsed(QuotaSaveNoticeUsedPercent ?? 100 - QuotaSaveNoticePercent);
    /// <summary>
    /// Tell the running agents how much quota and context they have (#535): at start and every <see cref="AgentUsageReportMinutes"/> while
    /// they work, through the tab status channel. On by default.
    /// </summary>
    public bool AgentUsageReport { get; set; } = true;
    public int AgentUsageReportMinutes { get; set; } = UsageReports.DefaultMinutes;
    /// <summary>
    /// Experimental (#279): when an account's quota is used up with no resets and a long wait, switch its running tabs to an equivalent
    /// model with quota left without asking, with a notification each time. Off by default; turning it on asks first.
    /// </summary>
    public bool AutoModelSwitch { get; set; }
    /// <summary>
    /// The context handover when a running tab changes agent, account or model without keeping its conversation (#375): "ask" (the
    /// default: a manual change asks, the switch question has a checkbox, an automatic switch hands over), "always" or "never".
    /// </summary>
    public string ContextHandoff { get; set; } = Handoff.Ask;
    /// <summary>The boost on a heavy tab (#525): "off", "suggest" (the default: a question at the tab) or "auto".</summary>
    public string Boost { get; set; } = BoostMode.Suggest;
    /// <summary>How long a boost lasts at least, in minutes (#529); after that it goes on for as long as the tab works hard.</summary>
    public int BoostMinutes { get; set; } = BoostPolicy.DefaultMinutes;
    /// <summary>
    /// The currency money amounts are also shown in (#294), as an approximation at the ECB reference rate: "USD" (the default) converts
    /// nothing and fetches no rate; otherwise one of <see cref="Currencies.All"/>.
    /// </summary>
    public string Currency { get; set; } = Currencies.Usd;
    /// <summary>
    /// Claude's advisor for every Claude tab and subtab, whatever the account (#303): "off" (the default), "opus" or "fable". Passed as
    /// <c>--advisor</c> only beside an explicit Sonnet or Haiku model (<see cref="AdvisorPolicy"/>). Replaces #180's main-window
    /// <c>ShowAdvisor</c> switch and per-project <c>Advisor</c>; a config without it is migrated once in <see cref="ConfigStore.Parse"/>.
    /// </summary>
    public string ClaudeAdvisor { get; set; } = AdvisorPolicy.Disabled;
    /// <summary>Global CLI zoom in percent of the terminal's default font size; 0 = terminal default (nothing is changed).</summary>
    public int ZoomPercent { get; set; }
    /// <summary>
    /// The main window's own zoom in percent (#298): the whole window content scales, one of <see cref="MainZoom.Steps"/> (50–200).
    /// Not <see cref="ZoomPercent"/>, which is the CLI text in the tabs. Saved at once, like that one.
    /// </summary>
    public int MainZoomPercent { get; set; } = MainZoom.Default;
    /// <summary>
    /// Zoom the main window out automatically on a screen with a lower physical density than the densest connected one
    /// (#301), on top of <see cref="MainZoomPercent"/>, which stays the user's own level. On by default.
    /// </summary>
    public bool MainZoomAuto { get; set; } = true;
    /// <summary>
    /// Hide the rows whose checkbox is unticked, subtabs too (#345); a running tab always stays visible. Off by default, so a
    /// config without it shows every row as before.
    /// </summary>
    public bool HideUnchecked { get; set; }
    public bool AutoRecoverWsl { get; set; }
    /// <summary>
    /// Show BoosterAI's Windows Terminal windows behind BoosterAI (#393). Off by default: the windows are a ghost that is never
    /// shown (#368 made hiding a toggle, #393 made it the rule), and the tabs are used in the terminal view. Windows only. It
    /// replaces the old <c>HideWsl</c> with the opposite meaning; that key is no longer read, so every saved config, also one
    /// with <c>"HideWsl": false</c>, gets the hidden default once (<see cref="ConfigStore.Parse"/>).
    /// </summary>
    public bool ShowWsl { get; set; }
    /// <summary>
    /// Preferred embedded terminal view layout (#399): "single" (default), "split-h", "split-v", "three", "grid-2x2" or "grid-3x2".
    /// Normalized with <see cref="BoosterAI.TerminalLayout.Normalize"/>; auto-adaptation to smaller windows does not overwrite it.
    /// </summary>
    public string TerminalLayout { get; set; } = BoosterAI.TerminalLayout.SingleId;
    /// <summary>Relative column widths and row heights for the chosen layout (#802). Null means equal panes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TerminalPaneSizes? TerminalPaneSizes { get; set; }
    /// <summary>
    /// Remembered tab IDs (<see cref="TabConfig.Id"/>) per pane slot in multi-pane terminal layouts (#409).
    /// Saved when opening multi-pane, switching or swapping panes, or changing to a multi-pane layout;
    /// never overwritten by automatic window-shrink fallback (<see cref="MainWindow.ReconcileTerminalLayout"/>).
    /// </summary>
    public List<string> TerminalPaneTabs { get; set; } = [];
    public string WebpageUrl { get; set; } = "";
    /// <summary>#746: the Issueflow view's zoom (WebView2 ZoomFactor, 1 = 100 %), restored when its pane shows again.</summary>
    public double IssueflowZoom { get; set; } = 1;
    /// <summary>#746: the Issueflow dashboard address last shown (with its in-page anchor); empty or anything else opens the dashboard's start.</summary>
    public string IssueflowPage { get; set; } = "";
    /// <summary>#746: the Issueflow pane was maximized (#532) when the terminal view last closed, so it is maximized again when the view opens.</summary>
    public bool IssueflowMaximized { get; set; }
    /// <summary>#766: with a validated token the dashboard loads in the background and BoosterAI shows its notifications.</summary>
    public bool IssueflowNotices { get; set; } = true;
    /// <summary>Folder "Find projects" searches; empty means <see cref="ProjectScanner.DefaultRoot"/> (Documents, else home).</summary>
    public string ProjectSearchRoot { get; set; } = "";
    /// <summary>Ask GitHub at start and then at most once a day whether a newer release exists.</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Update claude, codex and agy in the tab before they start, at most every 6 hours per CLI (tab-lib.sh's bs_update).</summary>
    public bool AutoUpdateClis { get; set; } = true;
    /// <summary>Show BoosterAI's animated logo in a tab before its agent starts, restarts or continues (tab-lib.sh's bs_logo, #242).</summary>
    public bool ShowTabLogo { get; set; } = true;
    /// <summary>
    /// The start page's row of model gauges under the tab list (#431): one per known plan window of the accounts the tabs use, the
    /// one with the most left highlighted. On by default; off hides the row.
    /// </summary>
    public bool ShowModelGauges { get; set; } = true;
    /// <summary>
    /// The last chosen chart ranges (#658), shared by every tab and account: the resource history in minutes, the usage chart's
    /// period in hours (0 fitted) and the token statistics' period in days (0 today). Null until chosen; a value no chart offers
    /// reads as the default (<see cref="ChartSpans"/>).
    /// </summary>
    public int? ResourceHistoryMinutes { get; set; }
    public int? UsageChartHours { get; set; }
    public int? StatisticsPeriodDays { get; set; }
    /// <summary>
    /// The terminal view's statistics pane (#775), shared by every such pane: the quota chart's period in hours (0 or null fitted, a
    /// value the pane does not offer reads as fitted), its Agent, Model (<see cref="QuotaTrendTab.ModelKey"/>) and Tab
    /// (<see cref="TabConfig.Id"/>) filters (null for all; one that no longer exists shows all), whether the filters are expanded, and
    /// the quota windows hidden in the chart (<see cref="UsageKind"/> names; unknown names are ignored).
    /// </summary>
    public int? PaneQuotaHours { get; set; }
    public string? PaneQuotaAgent { get; set; }
    public string? PaneQuotaModel { get; set; }
    public string? PaneQuotaTab { get; set; }
    public bool PaneQuotaFilters { get; set; }
    public List<string> PaneQuotaHiddenSeries { get; set; } = [];
    /// <summary>The keyboard shortcut hints on every page (#533, #537). On by default.</summary>
    public bool ShowShortcutHints { get; set; } = true;
    /// <summary>
    /// Let the tabs' agents report status and questions to BoosterAI through files in the session directory (TabChannel, #246/#247).
    /// On by default; read when a tab starts or restarts. Off: nothing of the channel is created and tabs start as without it.
    /// </summary>
    public bool TabStatusChannel { get; set; } = true;
    /// <summary>The agents in a main tab and its subtabs may send messages to each other through BoosterAI (#791). Needs <see cref="TabStatusChannel"/>.</summary>
    public bool TabMessages { get; set; } = true;
    /// <summary>
    /// Type /clear into an interactive claude tab once it has been idle for <see cref="AutoClearMinutes"/> (#69), once per idle
    /// period. Off by default; read when a tab starts or restarts (its CLI must run under tab-lib.sh's bs_pty).
    /// </summary>
    public bool AutoClearIdle { get; set; }
    /// <summary>Idle minutes before auto-clear; clamped to AutoClear.MinMinutes..MaxMinutes.</summary>
    public int AutoClearMinutes { get; set; } = AutoClear.DefaultMinutes;
    /// <summary>A version the user chose to skip ("Hoppa över den här versionen"); it is not offered again.</summary>
    public string? SkippedVersion { get; set; }
    /// <summary>When the last update check finished (UTC); drives the once-a-day check.</summary>
    public DateTime? LastUpdateCheck { get; set; }
    /// <summary>Last WSL update attempt and successful version pair; daily cache survives app restarts (#451).</summary>
    public DateTime? LastWslUpdateCheck { get; set; }
    public string? WslUpdateInstalled { get; set; }
    public string? WslUpdateLatest { get; set; }
    /// <summary>When the user dismissed the WSL notice; suppress all such notices for 24 hours.</summary>
    public DateTime? WslUpdateLater { get; set; }
    // Distribution-bound, conservative daily apt discovery cache (#454).
    public string? AptDistro { get; set; }
    public DateTime? LastAptCheck { get; set; }
    public DateTime? AptRefreshed { get; set; }
    public DateTime? AptLater { get; set; }
    public string? AptStatus { get; set; }
    /// <summary>Output that explains the last failed check or update, kept across restarts (#608).</summary>
    public string? AptDetails { get; set; }
    public int AptCount { get; set; }

    /// <summary>The version that ran last; a newer start moves it to <see cref="UpdatedFromVersion"/> (#245).</summary>
    public string? LastRunVersion { get; set; }
    /// <summary>The version this one was updated from: the "from" of the release page that the version link opens (#245).</summary>
    public string? UpdatedFromVersion { get; set; }
    /// <summary>Whether the user dismissed the WSL memory optimization banner on the main page (#76).</summary>
    public bool DismissedWslOptimization { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(TabConfig))]
[JsonSerializable(typeof(List<AgentAccount>))]
[JsonSerializable(typeof(List<AutoCompactSetting>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
internal partial class ConfigJsonContext : JsonSerializerContext;

public static class ConfigStore
{
    /// <summary>The user's real config: %APPDATA%\BoosterAI\config.json on Windows, ~/.config/BoosterAI/config.json on Linux.</summary>
    public static string RealPath { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BoosterAI", "config.json");

    /// <summary>The config in use: <see cref="RealPath"/> unless <see cref="UseFile"/> chose another file.</summary>
    public static string PathOnDisk { get; private set; } = RealPath;

    /// <summary>Reads (and saves) this file instead of the real config; used by <c>--config</c> for screenshots.</summary>
    public static void UseFile(string path)
    {
        PathOnDisk = Guard(System.IO.Path.GetFullPath(path));
        _customFile = true;
    }

    /// <summary>A file of BoosterAI's own next to the config in use (main-window.json, models-cache.json, logs, ...).</summary>
    public static string FileNextToConfig(string name) =>
        Guard(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(PathOnDisk)!, name));

    /// <summary>
    /// A folder no config file may be read or written in; the test assembly sets it to the real config folder (#282),
    /// so a test that forgets its own config fails instead of overwriting the user's tabs and accounts.
    /// </summary>
    internal static string? ForbiddenFolder { get; set; }

    /// <summary>Called with the path whenever <see cref="Guard"/> blocks an access; lets the test assembly notice blocked leaks even if the caller swallows the exception.</summary>
    internal static Action<string>? OnBlocked { get; set; }

    /// <summary>Returns <paramref name="path"/>, or throws when it lies in <see cref="ForbiddenFolder"/>.</summary>
    internal static string Guard(string path)
    {
        if (ForbiddenFolder is { } forbidden)
        {
            var full = System.IO.Path.GetFullPath(path);
            var folder = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(forbidden));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.Equals(folder, comparison) || full.StartsWith(folder + System.IO.Path.DirectorySeparatorChar, comparison))
            {
                OnBlocked?.Invoke(full);
                throw new InvalidOperationException("Access to the real BoosterAI config folder is blocked: " + full);
            }
        }
        return path;
    }

    // A --config file is never filled from the user's old BoosterStart config.
    private static bool _customFile;

    public static AppConfig Load()
    {
        Guard(PathOnDisk);
        if (!_customFile) LegacyNames.MigrateConfig(LegacyNames.OldConfigPath, PathOnDisk);
        try
        {
            if (File.Exists(PathOnDisk))
            {
                var cfg = Parse(File.ReadAllText(PathOnDisk));
                if (cfg is not null) return cfg;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // A broken file falls back to defaults; it is overwritten on the next save.
        }
        return Defaults();
    }

    /// <summary>
    /// Deserializes a config file and migrates old settings: no "AfterLaunch" but <c>"CloseAfterLaunch": true</c> means close.
    /// No "CloseButton" but the old checkbox <c>"MinimizeToTray"</c> means exit when off on Windows and the platform default otherwise (#657).
    /// The orchestra's Off/On/Run once (#152) keeps its meaning in the start command list (#255): On is the /orkester entry
    /// and Run once stays with it; a Run once stored while the orchestra was off (ignored then) is cleared, so choosing a
    /// command later does not silently run it once. A config without <see cref="AppConfig.ClaudeAdvisor"/> gets it from the old
    /// per-project advisors once (#303, <see cref="AdvisorPolicy.Migrate"/>); per-project values are never kept after reading.
    /// The old "Hide WSL" toggle's <c>HideWsl</c> (#368) is ignored and dropped at the next save: <see cref="AppConfig.ShowWsl"/>
    /// (#393) starts off, so the windows are hidden for everyone after the upgrade, whatever the toggle was.
    /// A config without <see cref="AppConfig.AssistantVoice"/> takes the AI assistant's agent, model and account from the voice
    /// rewrite's old keys (#665, <see cref="MigrateVoiceRewrite"/>). A config without <see cref="AppConfig.AssistantSpeechLanguageChosen"/>
    /// reads its messages aloud in the automatic language (#704), as does one with an unknown speech language.
    /// </summary>
    public static AppConfig? Parse(string json)
    {
        var cfg = JsonSerializer.Deserialize(json, ConfigJsonContext.Default.AppConfig);
        if (cfg is null) return null;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(nameof(AppConfig.AfterLaunch), out _)
            && root.TryGetProperty("CloseAfterLaunch", out var old) && old.ValueKind == JsonValueKind.True)
            cfg.AfterLaunch = AfterLaunchPolicy.Close;
        cfg.AfterLaunch = AfterLaunchPolicy.Normalize(cfg.AfterLaunch);
        // The close button setting (#657) replaces the checkbox "MinimizeToTray", which is read here and dropped at the next save.
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(nameof(AppConfig.CloseButton), out _)
            && root.TryGetProperty("MinimizeToTray", out var tray) && tray.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.CloseButton = CloseButtonPolicy.Migrate(tray.ValueKind == JsonValueKind.True, CloseButtonPolicy.TrayPlatform);
        cfg.CloseButton = CloseButtonPolicy.Normalize(cfg.CloseButton);
        cfg.VoiceSpeechModel = VoiceSpeechModels.NormalizeChoice(cfg.VoiceSpeechModel);
        if (cfg.AssistantSpeechGender is not ("male" or "female")) cfg.AssistantSpeechGender = "default";
        cfg.AssistantSpeechVolume = AssistantSpeech.ClampVolume(cfg.AssistantSpeechVolume);
        cfg.AssistantSpeechSource = EmbeddedSpeechVoices.NormalizeSource(cfg.AssistantSpeechSource);
        // Auto is the default for configs from before it existed too (#704): the language setting was a day old and experimental.
        if (cfg.AssistantSpeechLanguage is not (AppConfig.AutoSpeechLanguage or "sv" or "en")
            || root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(nameof(AppConfig.AssistantSpeechLanguageChosen), out _))
            cfg.AssistantSpeechLanguage = AppConfig.AutoSpeechLanguage;
        // v0.113.0 always wrote its default "small"; base or medium there can only come from the explicit UI (#611).
        if (!root.TryGetProperty(nameof(AppConfig.VoiceSpeechModelChosen), out _))
            cfg.VoiceSpeechModelChosen = cfg.VoiceSpeechModel is VoiceSpeechModels.BaseId or VoiceSpeechModels.MediumId;
        if (cfg.VoiceSpeechModel.Length == 0) cfg.VoiceSpeechModelChosen = false;
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(nameof(AppConfig.AssistantVoice), out _))
            MigrateVoiceRewrite(cfg, root);
        cfg.AssistantAgent = cfg.AssistantAgent is "claude" or "codex" ? cfg.AssistantAgent : "claude";
        if (string.IsNullOrWhiteSpace(cfg.AssistantModel)) cfg.AssistantModel = Catalog.StandardModel;
        if (!Catalog.EffortsFor(cfg.AssistantAgent).Contains(cfg.AssistantEffort ?? "")) cfg.AssistantEffort = Catalog.StandardEffort;
        cfg.ContextHandoff = Handoff.Normalize(cfg.ContextHandoff);
        cfg.Boost = BoostMode.Normalize(cfg.Boost);
        if (!root.TryGetProperty(nameof(AppConfig.AutoCompactMode), out _))
            cfg.AutoCompactMode = cfg.AutoCompactSettings.Any(s => AutoCompact.Resolve(s) is not null)
                ? AutoCompactPolicy.Manual : AutoCompactPolicy.Off;
        cfg.AutoCompactMode = AutoCompactPolicy.Normalize(cfg.AutoCompactMode);
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(nameof(AppConfig.ClaudeAdvisor), out _))
            cfg.ClaudeAdvisor = AdvisorPolicy.Migrate(cfg.Tabs);
        cfg.ClaudeAdvisor = AdvisorPolicy.NormalizeSetting(cfg.ClaudeAdvisor);
        cfg.TerminalLayout = BoosterAI.TerminalLayout.Normalize(cfg.TerminalLayout);
        if (cfg.TerminalPaneSizes?.Matches(BoosterAI.TerminalLayout.Get(cfg.TerminalLayout)) != true) cfg.TerminalPaneSizes = null;
        cfg.TerminalPaneTabs = BoosterAI.TerminalLayout.NormalizePaneTabs(cfg.TerminalPaneTabs);
        foreach (var tab in TabGroups.All(cfg.Tabs))
        {
            tab.Advisor = null;
            if (string.IsNullOrWhiteSpace(tab.Effort)) tab.Effort = Catalog.StandardEffort;
            tab.Command = StartCommands.OneLine(tab.Command);
            tab.CommandArgs = StartCommands.OneLine(tab.CommandArgs);
            if (!StartCommands.Has(tab)) tab.NonInteractive = false;
        }
        return cfg;
    }

    /// <summary>
    /// Moves the voice rewrite's own agent, model and account (before #665) to the AI assistant's. Röstförbättring is on for
    /// whoever used the improvement: automatic improvement was on, or the rewrite's agent, model, account, context or questions
    /// had been changed from their defaults. Everyone else starts with it off, like a new install. Runs only for a config
    /// without <see cref="AppConfig.AssistantVoice"/>; the old keys are dropped at the next save.
    /// </summary>
    private static void MigrateVoiceRewrite(AppConfig cfg, JsonElement root)
    {
        static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var agent = Text(root, "VoiceRewriteAgent");
        var model = Text(root, "VoiceRewriteModel");
        var account = Text(root, "VoiceRewriteAccount");
        if (agent is "claude" or "codex") cfg.AssistantAgent = agent;
        if (!string.IsNullOrWhiteSpace(model)) cfg.AssistantModel = model;
        if (account is not null) cfg.AssistantAccount = account;
        var defaults = new AppConfig();
        cfg.AssistantVoice = cfg.VoiceAutoRewrite
            || agent is not null && agent != defaults.AssistantAgent
            || !string.IsNullOrWhiteSpace(model) && !string.Equals(model, defaults.AssistantModel, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(account)
            || cfg.VoiceRewriteContext != defaults.VoiceRewriteContext
            || cfg.VoiceRewriteQuestions != defaults.VoiceRewriteQuestions;
    }

    /// <summary>The config as it is on disk now, or null when there is none or it cannot be read; never migrates.</summary>
    public static AppConfig? TryRead()
    {
        Guard(PathOnDisk);
        try
        {
            return File.Exists(PathOnDisk) ? Parse(File.ReadAllText(PathOnDisk)) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A detached copy, e.g. the baseline <see cref="ConfigMerge"/> compares against.</summary>
    public static AppConfig Copy(AppConfig cfg) =>
        JsonSerializer.Deserialize(JsonSerializer.Serialize(cfg, ConfigJsonContext.Default.AppConfig), ConfigJsonContext.Default.AppConfig)!;

    public static void Save(AppConfig cfg)
    {
        Guard(PathOnDisk);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOnDisk)!);
        var tmp = PathOnDisk + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, ConfigJsonContext.Default.AppConfig));
        File.Move(tmp, PathOnDisk, overwrite: true);
    }

    /// <summary>First start: no projects; the start window asks for them.</summary>
    private static AppConfig Defaults() => new();
}

/// <summary>
/// Every running BoosterAI keeps the config it loaded and saves all of it (update checks every few minutes,
/// tab moves, Start, closing), and nothing stops a second instance (e.g. one started from the shortcut while
/// another waits in the tray). Before a save, settings that another instance changed on disk while this one
/// left them alone are taken over instead of being written back with the old value (#61: a zoom choice
/// reverted to 0). Tabs are not merged.
/// </summary>
public static class ConfigMerge
{
    private sealed record Setting(Func<AppConfig, object?> Get, Action<AppConfig, AppConfig> Take);

    private static Setting S<T>(Func<AppConfig, T> get, Action<AppConfig, T> set) => new(c => get(c), (to, from) => set(to, get(from)));

    private static readonly Setting[] Settings =
    [
        S(c => c.VoiceInputDevice, (c, v) => c.VoiceInputDevice = v),
        S(c => c.VoicePushToTalkKey, (c, v) => c.VoicePushToTalkKey = v),
        S(c => c.VoiceSpeechModel, (c, v) => c.VoiceSpeechModel = v),
        S(c => c.VoiceSpeechModelChosen, (c, v) => c.VoiceSpeechModelChosen = v),
        S(c => c.VoiceKeepModelWarm, (c, v) => c.VoiceKeepModelWarm = v),
        S(c => c.VoiceAutoRewrite, (c, v) => c.VoiceAutoRewrite = v),
        S(c => c.VoiceRewriteContext, (c, v) => c.VoiceRewriteContext = v),
        S(c => c.VoiceRewriteQuestions, (c, v) => c.VoiceRewriteQuestions = v),
        S(c => c.VoiceAutoSubmit, (c, v) => c.VoiceAutoSubmit = v),
        S(c => c.VoiceAutoSubmitSeconds, (c, v) => c.VoiceAutoSubmitSeconds = v),
        S(c => c.AssistantAgent, (c, v) => c.AssistantAgent = v),
        S(c => c.AssistantModel, (c, v) => c.AssistantModel = v),
        S(c => c.AssistantAccount, (c, v) => c.AssistantAccount = v),
        S(c => c.AssistantEffort, (c, v) => c.AssistantEffort = v),
        S(c => c.AssistantVoice, (c, v) => c.AssistantVoice = v),
        S(c => c.AssistantMonitor, (c, v) => c.AssistantMonitor = v),
        S(c => c.AssistantMonitorLine, (c, v) => c.AssistantMonitorLine = v),
        S(c => c.AssistantMonitorIssues, (c, v) => c.AssistantMonitorIssues = v),
        S(c => c.AssistantSpeechGender, (c, v) => c.AssistantSpeechGender = v),
        S(c => c.AssistantSpeechVolume, (c, v) => c.AssistantSpeechVolume = v),
        S(c => c.AssistantReadAloud, (c, v) => c.AssistantReadAloud = v),
        S(c => c.AssistantSpeechMuted, (c, v) => c.AssistantSpeechMuted = v),
        S(c => c.AssistantSpeechLanguage, (c, v) => c.AssistantSpeechLanguage = v),
        S(c => c.AssistantSpeechLanguageChosen, (c, v) => c.AssistantSpeechLanguageChosen = v),
        S(c => c.AssistantSpeechSource, (c, v) => c.AssistantSpeechSource = v),
        S(c => c.AssistantMonitorMinutes, (c, v) => c.AssistantMonitorMinutes = v),
        S(c => c.AutoCompactMode, (c, v) => c.AutoCompactMode = v),
        S(c => JsonSerializer.Serialize(c.AutoCompactSettings, ConfigJsonContext.Default.ListAutoCompactSetting),
            (c, v) => c.AutoCompactSettings = JsonSerializer.Deserialize(v, ConfigJsonContext.Default.ListAutoCompactSetting) ?? []),
        S(c => JsonSerializer.Serialize(c.Accounts, ConfigJsonContext.Default.ListAgentAccount),
            (c, v) => c.Accounts = JsonSerializer.Deserialize(v, ConfigJsonContext.Default.ListAgentAccount) ?? []),
        S(c => JsonSerializer.Serialize(c.DefaultAccountNames.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
                ConfigJsonContext.Default.DictionaryStringString),
            (c, v) => c.DefaultAccountNames = JsonSerializer.Deserialize(v, ConfigJsonContext.Default.DictionaryStringString) ?? []),
        S(c => c.WslDistro, (c, v) => c.WslDistro = v),
        S(c => c.LinuxTerminal, (c, v) => c.LinuxTerminal = v),
        S(c => c.ColorTheme, (c, v) => c.ColorTheme = v),
        S(c => c.Language, (c, v) => c.Language = v),
        S(c => c.AppTheme, (c, v) => c.AppTheme = v),
        S(c => c.AfterLaunch, (c, v) => c.AfterLaunch = v),
        S(c => c.CloseButton, (c, v) => c.CloseButton = v),
        S(c => c.TrayNoticeShown, (c, v) => c.TrayNoticeShown = v),
        S(c => c.Notifications, (c, v) => c.Notifications = v),
        S(c => c.ApprovalNotifications, (c, v) => c.ApprovalNotifications = v),
        S(c => c.IdleNotifications, (c, v) => c.IdleNotifications = v),
        S(c => c.SoundEffects, (c, v) => c.SoundEffects = v),
        S(c => c.QuestionSound, (c, v) => c.QuestionSound = v),
        S(c => c.SoundVolume, (c, v) => c.SoundVolume = v),
        S(c => c.QuotaWarn, (c, v) => c.QuotaWarn = v),
        S(c => c.QuotaWarnPercent, (c, v) => c.QuotaWarnPercent = v),
        S(c => c.QuotaSaveNotice, (c, v) => c.QuotaSaveNotice = v),
        S(c => c.AgentUsageReport, (c, v) => c.AgentUsageReport = v),
        S(c => c.AgentUsageReportMinutes, (c, v) => c.AgentUsageReportMinutes = v),
        S(c => c.QuotaSaveNoticePercent, (c, v) => c.QuotaSaveNoticePercent = v),
        S(c => c.QuotaWarnUsedPercent, (c, v) => c.QuotaWarnUsedPercent = v),
        S(c => c.QuotaSaveNoticeUsedPercent, (c, v) => c.QuotaSaveNoticeUsedPercent = v),
        S(c => c.AutoModelSwitch, (c, v) => c.AutoModelSwitch = v),
        S(c => c.ContextHandoff, (c, v) => c.ContextHandoff = v),
        S(c => c.Boost, (c, v) => c.Boost = v),
        S(c => c.BoostMinutes, (c, v) => c.BoostMinutes = v),
        S(c => c.Currency, (c, v) => c.Currency = v),
        S(c => c.ClaudeAdvisor, (c, v) => c.ClaudeAdvisor = v),
        S(c => c.ZoomPercent, (c, v) => c.ZoomPercent = v),
        S(c => c.MainZoomPercent, (c, v) => c.MainZoomPercent = v),
        S(c => c.MainZoomAuto, (c, v) => c.MainZoomAuto = v),
        S(c => c.HideUnchecked, (c, v) => c.HideUnchecked = v),
        S(c => c.AutoRecoverWsl, (c, v) => c.AutoRecoverWsl = v),
        S(c => c.ShowWsl, (c, v) => c.ShowWsl = v),
        S(c => c.TerminalLayout, (c, v) => c.TerminalLayout = v),
        new(c => c.TerminalPaneSizes is { } sizes ? JsonSerializer.Serialize(sizes, ConfigJsonContext.Default.TerminalPaneSizes) : null,
            (to, from) => to.TerminalPaneSizes = from.TerminalPaneSizes?.LayoutId == to.TerminalLayout ? from.TerminalPaneSizes : null),
        S(c => JsonSerializer.Serialize(c.TerminalPaneTabs, ConfigJsonContext.Default.ListString),
            (c, v) => c.TerminalPaneTabs = BoosterAI.TerminalLayout.NormalizePaneTabs(
                JsonSerializer.Deserialize(v, ConfigJsonContext.Default.ListString))),
        S(c => c.WebpageUrl, (c, v) => c.WebpageUrl = v),
        S(c => c.IssueflowZoom, (c, v) => c.IssueflowZoom = v),
        S(c => c.IssueflowPage, (c, v) => c.IssueflowPage = v),
        S(c => c.IssueflowMaximized, (c, v) => c.IssueflowMaximized = v),
        S(c => c.IssueflowNotices, (c, v) => c.IssueflowNotices = v),
        S(c => c.ProjectSearchRoot, (c, v) => c.ProjectSearchRoot = v),
        S(c => c.AutoUpdateClis, (c, v) => c.AutoUpdateClis = v),
        S(c => c.ShowTabLogo, (c, v) => c.ShowTabLogo = v),
        S(c => c.ShowModelGauges, (c, v) => c.ShowModelGauges = v),
        S(c => c.ResourceHistoryMinutes, (c, v) => c.ResourceHistoryMinutes = v),
        S(c => c.UsageChartHours, (c, v) => c.UsageChartHours = v),
        S(c => c.StatisticsPeriodDays, (c, v) => c.StatisticsPeriodDays = v),
        S(c => c.PaneQuotaHours, (c, v) => c.PaneQuotaHours = v),
        S(c => c.PaneQuotaAgent, (c, v) => c.PaneQuotaAgent = v),
        S(c => c.PaneQuotaModel, (c, v) => c.PaneQuotaModel = v),
        S(c => c.PaneQuotaTab, (c, v) => c.PaneQuotaTab = v),
        S(c => c.PaneQuotaFilters, (c, v) => c.PaneQuotaFilters = v),
        S(c => JsonSerializer.Serialize(c.PaneQuotaHiddenSeries, ConfigJsonContext.Default.ListString),
            (c, v) => c.PaneQuotaHiddenSeries = JsonSerializer.Deserialize(v, ConfigJsonContext.Default.ListString) ?? []),
        S(c => c.ShowShortcutHints, (c, v) => c.ShowShortcutHints = v),
        S(c => c.TabStatusChannel, (c, v) => c.TabStatusChannel = v),
        S(c => c.TabMessages, (c, v) => c.TabMessages = v),
        S(c => c.AutoClearIdle, (c, v) => c.AutoClearIdle = v),
        S(c => c.AutoClearMinutes, (c, v) => c.AutoClearMinutes = v),
        S(c => c.CheckForUpdates, (c, v) => c.CheckForUpdates = v),
        S(c => c.SkippedVersion, (c, v) => c.SkippedVersion = v),
        S(c => c.LastUpdateCheck, (c, v) => c.LastUpdateCheck = v),
        S(c => c.LastWslUpdateCheck, (c, v) => c.LastWslUpdateCheck = v),
        S(c => c.WslUpdateInstalled, (c, v) => c.WslUpdateInstalled = v),
        S(c => c.WslUpdateLatest, (c, v) => c.WslUpdateLatest = v),
        S(c => c.WslUpdateLater, (c, v) => c.WslUpdateLater = v),
        S(c => c.AptDistro, (c, v) => c.AptDistro = v),
        S(c => c.LastAptCheck, (c, v) => c.LastAptCheck = v),
        S(c => c.AptRefreshed, (c, v) => c.AptRefreshed = v),
        S(c => c.AptLater, (c, v) => c.AptLater = v),
        S(c => c.AptStatus, (c, v) => c.AptStatus = v),
        S(c => c.AptDetails, (c, v) => c.AptDetails = v),
        S(c => c.AptCount, (c, v) => c.AptCount = v),

        S(c => c.LastRunVersion, (c, v) => c.LastRunVersion = v),
        S(c => c.UpdatedFromVersion, (c, v) => c.UpdatedFromVersion = v),
        S(c => c.DismissedWslOptimization, (c, v) => c.DismissedWslOptimization = v),
    ];

    /// <summary>
    /// Copies into <paramref name="mine"/> each setting (not the tabs) that <paramref name="disk"/> changed since
    /// <paramref name="baseline"/> (what this instance last loaded or saved) while <paramref name="mine"/> still
    /// has the baseline value. True when anything was taken.
    /// </summary>
    public static bool TakeOthers(AppConfig mine, AppConfig baseline, AppConfig disk)
    {
        var taken = false;
        foreach (var s in Settings)
        {
            if (Equals(s.Get(mine), s.Get(baseline)) && !Equals(s.Get(disk), s.Get(baseline)))
            {
                s.Take(mine, disk);
                taken = true;
            }
        }
        return taken;
    }
}

/// <summary>Projects on disk, individual tabs at launch. Child directories always come from their project.</summary>
public static class TabGroups
{
    /// <summary>Every saved tab, projects and their subtabs, without touching their directories (unlike <see cref="Flatten"/>).</summary>
    public static IEnumerable<TabConfig> All(IEnumerable<TabConfig> projects) => projects.SelectMany(p => new[] { p }.Concat(p.SubTabs));

    public static IEnumerable<TabConfig> Flatten(IEnumerable<TabConfig> projects)
    {
        foreach (var project in projects)
        {
            yield return project;
            foreach (var child in project.SubTabs)
            {
                child.Directory = project.Directory;
                yield return child;
            }
        }
    }
}
