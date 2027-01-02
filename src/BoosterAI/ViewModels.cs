using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Threading;

namespace BoosterAI;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed partial class TabViewModel : Observable
{
    private readonly MainViewModel _owner;
    public string Id { get; }
    public TabViewModel? Parent { get; internal set; }
    public bool IsSubTab => Parent is not null;
    public bool IsProject => Parent is null;
    private bool _expanded;
    /// <summary>Kept in the config for compatibility only (#196): subtabs are always shown, so this no longer hides anything.</summary>
    public bool Expanded { get => _expanded; set => Set(ref _expanded, value); }
    public bool CanRemoveSubTab => IsSubTab && !HasOpenTerminal && !IsAlive;
    /// <summary>The subtab's × and its menu item explain why they are inactive while its terminal tab is open (#196).</summary>
    public string RemoveSubTabTip => Loc.Get(CanRemoveSubTab ? "subtab.remove.tip" : "subtab.remove.blocked");
    public string RemoveSubTabName => Loc.Format("subtab.remove.name", Name);
    /// <summary>A disabled menu item cannot take focus, so its header carries the reason for screen readers.</summary>
    public string RemoveSubTabMenu => Loc.Get(CanRemoveSubTab ? "subtab.remove" : "subtab.remove.menu.blocked");
    /// <summary>The accessible name of the row's ⋯ (more options) button.</summary>
    public string MoreName => Loc.Format("row.more.name", Name);
    public string SubTabOfName => Parent is null ? "" : Loc.Format("subtab.of", Parent.Name);
    public bool CanRemoveProject => _owner.CanRemoveProject(this);
    public string ProjectRemovalHint => Loc.Get("project.remove.blocked");
    internal void GroupChanged() => Raise(nameof(CanRemoveProject));

    /// <summary>
    /// The group card (#196): a project with subtabs and its subtabs are drawn as one card, one segment per row. A project
    /// row with subtabs is the card's top, the last subtab its bottom; a project without subtabs is no group.
    /// </summary>
    public bool InGroup => IsSubTab || _owner.Tabs.Any(t => t.Parent == this);
    public bool GroupTop => IsProject && InGroup;
    public bool GroupBottom
    {
        get
        {
            if (Parent is not { } parent) return false;
            var index = _owner.Tabs.IndexOf(this);
            return index >= 0 && (index + 1 == _owner.Tabs.Count || _owner.Tabs[index + 1].Parent != parent);
        }
    }
    /// <summary>The group's colour: the project's, also on its subtab rows.</summary>
    public IBrush GroupColorBrush => (Parent ?? this).ColorBrush;

    /// <summary>
    /// The agent's status block under the row is shown or still folding away (#292); set by the view's ExpandPanel. A tab
    /// outside a group then gets the group card on its own, so row and status share one background; a tab in a group keeps its
    /// group's card, with the status inside it.
    /// </summary>
    public bool AgentStatusOpen
    {
        get => _agentStatusOpen;
        set
        {
            if (_agentStatusOpen == value) return;
            _agentStatusOpen = value;
            Raise(nameof(AgentStatusOpen));
            RaiseCard();
        }
    }
    private bool _agentStatusOpen;
    /// <summary>The row is drawn on a group card (#196): its subtab group's, or its own while its agent status shows (#292).</summary>
    public bool OnCard => InGroup || _agentStatusOpen;
    public bool CardTop => GroupTop || !InGroup && _agentStatusOpen;
    public bool CardBottom => GroupBottom || !InGroup && _agentStatusOpen;
    private void RaiseCard()
    {
        Raise(nameof(OnCard));
        Raise(nameof(CardTop));
        Raise(nameof(CardBottom));
    }

    private void RaiseRemoveSubTab()
    {
        Raise(nameof(CanRemoveSubTab));
        Raise(nameof(RemoveSubTabTip));
        Raise(nameof(RemoveSubTabMenu));
    }

    private string _name, _directory, _llm, _model, _effort;
    private int _colorIndex;
    private string _account = "";
    private bool _enabled, _orkester, _nonInteractive;
    private string _command = "", _commandArgs = "";
    private bool? _hasOrkester;

    /// <param name="index">The colour index when the config has none (ColorIndex -1 and no palette colour).</param>
    public TabViewModel(TabConfig c, MainViewModel owner, int index)
    {
        _owner = owner;
        Id = c.Id;
        _expanded = c.Expanded;
        _name = c.Name; _directory = c.Directory; _enabled = c.Enabled;
        _colorIndex = c.ColorIndex >= 0 ? c.ColorIndex : LegacyIndex(c.Color, index);
        _llm = Catalog.Llms.Contains(c.Llm) ? c.Llm : Catalog.DefaultLlm;
        _model = string.IsNullOrWhiteSpace(c.Model) ? Catalog.StandardModel : c.Model;
        _effort = string.IsNullOrWhiteSpace(c.Effort) ? Catalog.StandardEffort : c.Effort.Trim();
        _orkester = c.Orkester;
        _command = StartCommands.OneLine(c.Command);
        _commandArgs = StartCommands.OneLine(c.CommandArgs);
        _nonInteractive = c.NonInteractive;
        _account = c.Account ?? "";
        _modelMemory = c.ModelMemory is null ? [] : new Dictionary<string, string>(c.ModelMemory);
        _effortMemory = c.EffortMemory is null ? [] : new Dictionary<string, string>(c.EffortMemory);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Name) or nameof(Llm) or nameof(StatusText) or nameof(Account)) Raise(nameof(PeekHeader));
            if (e.PropertyName is nameof(Llm) or nameof(Model) or nameof(Effort) or nameof(Account) or nameof(SelectedAgentChoice) or nameof(AccountLabel))
            {
                Raise(nameof(AgentModelChoiceText));
                Raise(nameof(PeekAgentName));
                Raise(nameof(PeekAccountText));
                Raise(nameof(PeekHasAccount));
                Raise(nameof(PeekAccountTip));
                Raise(nameof(PeekModelText));
                Raise(nameof(PeekHasModel));
            }
            if (e.PropertyName is nameof(HasStatus) or nameof(IsBoosted)) Raise(nameof(ShowPerformanceIndicator));
            if (e.PropertyName is nameof(ShowPerformanceIndicator) or nameof(HasStatusIndicatorText) or nameof(HasStatusDiff))
                Raise(nameof(ShowStatusPeek));
            if (e.PropertyName is nameof(StatusText)) { Raise(nameof(StatusDisplay)); Raise(nameof(HasStatusText)); Raise(nameof(ShowPeekLoad)); RaiseStatusIndicator(); }
            if (e.PropertyName is nameof(StatusText) or nameof(StatusTip)) { Raise(nameof(PeekDetail)); Raise(nameof(HasPeekDetail)); Raise(nameof(PeekExplanation)); Raise(nameof(HasPeekExplanation)); Raise(nameof(ShowPeekLoad)); }
            if (e.PropertyName is nameof(PeekLoad) or nameof(HasPeekLoad) or nameof(Restarting) or nameof(AwaitingApproval)) Raise(nameof(ShowPeekLoad));
            if (e.PropertyName is nameof(HasTerminalQuestions) or nameof(AwaitingApproval) or nameof(Restarting) or nameof(IsRunning))
                CheckMonitorPrompt();
            // The active tab and typing only show while the CLI runs (#302); StatusText follows the state and closing.
            if (e.PropertyName is nameof(StatusText) or nameof(Directory)) RaiseFocus();
        };
    }

    public string Name
    {
        get => _name;
        set
        {
            if (!Set(ref _name, value)) return;
            Raise(nameof(StatusActionName));
            Raise(nameof(OpenTip));
            Raise(nameof(ReloadName));
            Raise(nameof(RestartTip));
            Raise(nameof(StartName));
            Raise(nameof(ShowTerminalHelp));
            Raise(nameof(ReorderName));
            Raise(nameof(MoreName));
            Raise(nameof(RemoveSubTabName));
            RaiseChannel();
            foreach (var child in _owner.Tabs.Where(t => t.Parent == this)) child.Raise(nameof(SubTabOfName));
            _owner.RaiseLaunchTip();
        }
    }

    // Rename from the row menu or F2 (#258): the name is edited in a box that replaces the name cell until Enter or focus loss
    // saves it or Escape cancels it. The row's own Name keeps its old value until the new one is valid, so nothing half-typed
    // is saved, shown in the terminal title or used by another row.
    private bool _renaming;
    private string _renameText = "";
    private string _renameError = "";
    public bool IsRenaming => _renaming;
    public bool ShowProjectName => IsProject && !_renaming;
    public bool ShowSubTabName => IsSubTab && !_renaming;
    public string RenameText { get => _renameText; set { if (Set(ref _renameText, value) && _renameError != "") RenameError = ""; } }
    public string RenameError
    {
        get => _renameError;
        private set { if (Set(ref _renameError, value)) { Raise(nameof(HasRenameError)); Raise(nameof(RenameHelp)); } }
    }
    public bool HasRenameError => _renameError != "";
    public string RenameBoxName => Loc.Format(IsSubTab ? "rename.box.subtab" : "rename.box.tab", Name);
    public string RenameHelp => _renameError != "" ? _renameError : Loc.Get("rename.help");

    internal void BeginRename()
    {
        _renameText = Name;
        _renameError = "";
        _renaming = true;
        foreach (var n in new[] { nameof(RenameText), nameof(RenameError), nameof(HasRenameError), nameof(RenameHelp), nameof(RenameBoxName), nameof(IsRenaming), nameof(ShowProjectName), nameof(ShowSubTabName) }) Raise(n);
    }

    internal void EndRename()
    {
        _renaming = false;
        _renameError = "";
        foreach (var n in new[] { nameof(RenameError), nameof(HasRenameError), nameof(RenameHelp), nameof(IsRenaming), nameof(ShowProjectName), nameof(ShowSubTabName) }) Raise(n);
    }

    /// <summary>Saves the typed name when it is valid (true; also when unchanged), otherwise keeps the box open with the reason.</summary>
    internal bool CommitRename()
    {
        if (!_renaming) return true;
        var error = _owner.RenameProblem(this, _renameText);
        if (error != "") { RenameError = error; _owner.ShowStatus(error); return false; }
        var trimmed = _renameText.Trim();
        var old = Name;
        EndRename();
        if (trimmed != old.Trim()) _owner.ApplyRename(this, old, trimmed);
        return true;
    }

    /// <summary>
    /// Tooltip and accessible name of the row's Start checkbox: what ticking it means, or that unticking a running row closes it
    /// (#151, #272). While a session runs, ticking a tab that is not open starts it at once (#339), and the tip says so.
    /// </summary>
    public string OpenTip => Loc.Format(IsAlive ? "tab.open.alive" : StartsOnTick ? "tab.open.live" : "tab.open.tip", Name);
    internal void RaiseOpenTip() => Raise(nameof(OpenTip));

    /// <summary>Whether ticking this row now starts it (#339): a session runs and this tab has no open terminal tab.</summary>
    internal bool StartsOnTick => !Enabled && !CanShowTerminalState && !IsClosing && !_owner.IsClosingAll && _owner.SessionRunning;

    /// <summary>A ticked row that is not running is the only kind Start opens; this is the one the accent fill marks.</summary>
    public bool WillStart => Enabled && !IsAlive;
    /// <summary>Start with /orkester (#152); in the start command list (#255) its own entry at the top.</summary>
    public bool Orkester
    {
        get => _orkester;
        set { if (Set(ref _orkester, value)) StartCommandChanged(); }
    }

    /// <summary>Run the start command once (#255: any command); kept while no command is chosen, shown only with one.</summary>
    public bool NonInteractive { get => _nonInteractive; set { if (Set(ref _nonInteractive, value)) StartCommandChanged(); } }

    /// <summary>The global Claude advisor changed (#303): a running Claude tab whose launch would now differ shows as changed.</summary>
    internal void AdvisorChanged() { if (_llm == "claude") ChoiceChanged(); }
    // The model and effort last used per agent and account on this tab (#257, #594); see TabConfig.ModelMemory / EffortMemory.
    private readonly Dictionary<string, string> _modelMemory;
    private readonly Dictionary<string, string> _effortMemory;
    private bool _applyingMemory;

    private static string MemoryKey(string llm, string account) => account == "" || !Accounts.Supports(llm) ? llm : llm + "/" + account;

    /// <summary>Remembers the current model for the current agent and account, unless it is not one the agent offers.</summary>
    private void RememberModel()
    {
        if (Catalog.ModelsFor(_llm).Contains(_model)) _modelMemory[MemoryKey(_llm, _account)] = _model;
    }

    /// <summary>The model remembered for the agent and account when the agent still offers it; otherwise null (use the default).</summary>
    private string? RecalledModel(string llm, string account) =>
        _modelMemory.TryGetValue(MemoryKey(llm, account), out var m) && Catalog.ModelsFor(llm).Contains(m) ? m : null;

    private void ApplyRecalledModel(string model)
    {
        _applyingMemory = true;
        try { Model = model; }
        finally { _applyingMemory = false; }
    }

    /// <summary>Remembers the current effort for the current agent and account when the agent supports it (#594).</summary>
    private void RememberEffort()
    {
        if (Catalog.SupportsEffort(_llm) && Catalog.EffortsFor(_llm).Contains(_effort)) _effortMemory[MemoryKey(_llm, _account)] = _effort;
    }

    /// <summary>The effort remembered for the agent and account when the agent still offers it; otherwise null.</summary>
    private string? RecalledEffort(string llm, string account) =>
        Catalog.SupportsEffort(llm) && _effortMemory.TryGetValue(MemoryKey(llm, account), out var e) && Catalog.EffortsFor(llm).Contains(e) ? e : null;

    private void ApplyRecalledEffort(string effort)
    {
        _applyingMemory = true;
        try { Effort = effort; }
        finally { _applyingMemory = false; }
    }

    public string Effort
    {
        get => _effort;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? Catalog.StandardEffort : value.Trim();
            if (!Set(ref _effort, next)) return;
            if (!_applyingMemory) RememberEffort();
            ChoiceChanged();
        }
    }

    public string Model
    {
        get => _model;
        set
        {
            var usedFableQuota = UsesFableQuota;
            if (!Set(ref _model, value?.Trim() ?? "")) return;
            if (!_applyingMemory) RememberModel();
            if (usedFableQuota != UsesFableQuota) AccountQuotaChoiceChanged();
            ChoiceChanged();
        }
    }

    internal bool UsesFableQuota => _llm == "claude" && ClaudeFableUsage.IsFableModel(_model);
    internal string? QuotaAccountKey => _account == "" ? "" : Accounts.Find(_owner.AccountsFor(_llm), _llm, _account)?.Directory;

    private void AccountQuotaChoiceChanged() => Dispatcher.UIThread.Post(() =>
    {
        // Apply the final agent, model and account after the ComboBox has finished committing its selection.
        RaiseLlms();
        _owner.RefreshFableQuota(this);
    });

    /// <summary>
    /// The tab's account (#186): an <see cref="AgentAccount.Id"/> of this agent, or "" for its default account. Saved per tab, so
    /// a project and each of its subtabs keep their own choice. An id that is no longer configured stays saved (the launch then
    /// refuses the tab) instead of quietly switching to another login.
    /// </summary>
    public string Account
    {
        get => _account;
        set
        {
            RememberModel();
            RememberEffort();
            if (!Set(ref _account, value ?? "")) return;
            if (RecalledModel(_llm, _account) is { } recalled) ApplyRecalledModel(recalled);
            if (RecalledEffort(_llm, _account) is { } recalledEffort) ApplyRecalledEffort(recalledEffort);
            Raise(nameof(SelectedAgentChoice));
            Raise(nameof(AccountLabel));
            Raise(nameof(HasAccount));
            // Only a missing account's own entry depends on the choice; refresh the list after the selection commits.
            AccountQuotaChoiceChanged();
            ChoiceChanged();
            // Claude's and Codex's user commands live in the account's directory (#255).
            _owner.CheckCommands(this);
        }
    }

    /// <summary>
    /// The Agent box (#194): one entry per agent and account, grouped per agent in <see cref="Llms"/> order. An agent with
    /// accounts besides its default one lists the default account first (with its name, #192), then its accounts in Settings
    /// order, all with the account shown; any other agent has one entry without it. A saved account that no longer exists
    /// keeps an entry of its own, so the choice stays visible instead of quietly switching login.
    /// </summary>
    public IReadOnlyList<AgentChoice> AgentChoices => AgentChoicesForModel(_llm, _model);

    internal IReadOnlyList<AgentChoice> AgentChoicesForModel(string agent, string model) => AgentChoicesFor(_owner, Llms, agent, model, _llm, _account);

    /// <summary>
    /// The roster for <paramref name="llms"/> with <paramref name="agent"/>'s draft <paramref name="model"/>; a saved
    /// <paramref name="currentAccount"/> of <paramref name="current"/> that no longer exists keeps an entry. Shared by the tabs and
    /// the AI assistant's picker (#670).
    /// </summary>
    internal static IReadOnlyList<AgentChoice> AgentChoicesFor(MainViewModel owner, IEnumerable<string> llms, string agent, string model, string current, string currentAccount)
    {
        var list = new List<AgentChoice>();
        foreach (var llm in llms)
        {
            var accounts = owner.AccountsFor(llm);
            var includeFable = llm == "claude" && agent == "claude" && ClaudeFableUsage.IsFableModel(model);
            var missing = llm == current && currentAccount != "" && accounts.All(a => a.Id != currentAccount);
            var withLogin = Accounts.Supports(llm);
            if (accounts.Count == 0 && !missing)
            {
                list.Add(Roster(owner, new(llm, "", "", false, null, owner.LimitIndicatorOf(llm, "", includeFable), owner.LimitNoteOf(llm, "")), "", "", true, withLogin));
                continue;
            }
            list.Add(Roster(owner, new(llm, "", owner.DefaultAccountName(llm), true, AccountTip(owner, llm, owner.DefaultAccountName(llm), Accounts.DefaultDirectory(llm), ""), owner.LimitIndicatorOf(llm, "", includeFable), owner.LimitNoteOf(llm, "")),
                "", "", true, withLogin));
            list.AddRange(accounts.Select(a => Roster(owner, new AgentChoice(llm, a.Id, a.Name, true, AccountTip(owner, llm, a.Name, a.Directory, a.Directory),
                owner.LimitIndicatorOf(llm, a.Directory, includeFable), owner.LimitNoteOf(llm, a.Directory)), a.Id, a.Directory, false, withLogin)));
            if (missing) list.Add(new(llm, currentAccount, Loc.Format("account.missing", currentAccount), true, Loc.Format("account.missing", currentAccount)) { TabCount = owner.TabsUsingAccount(llm, currentAccount) });
        }
        // #327: only installed agents are listed (Llms leaves out the others after the first setup check); a divider line
        // separates each agent's group from the one before.
        for (var i = 1; i < list.Count; i++)
            if (list[i].GroupStart) list[i] = list[i] with { Divider = true };
        // The marker on the entry with the most quota left, when there is a choice between known levels.
        var known = list.Where(c => c.Limit is not null).ToList();
        if (known.Count >= 2 && known.MinBy(c => c.Limit!.UsedPercent) is { } best && best.Limit!.UsedPercent < 100)
            list[list.IndexOf(best)] = best with { Best = true };
        return list;
    }

    /// <summary>A roster entry (#326): the group header on an agent's first entry, login status, tabs using it and the monthly credit limit.</summary>
    private static AgentChoice Roster(MainViewModel owner, AgentChoice choice, string accountId, string key, bool groupStart, bool withLogin) => choice with
    {
        GroupStart = groupStart,
        Login = withLogin ? owner.KnownLoginStatus(choice.Llm, key) ?? AccountLoginStatus.Unknown : null,
        TabCount = owner.TabsUsingAccount(choice.Llm, accountId),
        Monthly = owner.MonthlyCreditsOf(choice.Llm, key) is { } m ? LimitText.MonthlyCreditsLine(m, owner.LimitsClock()) : "",
    };

    /// <summary>The account's name, directory and, when a check in Settings has answered, its login status.</summary>
    private static string AccountTip(MainViewModel owner, string llm, string name, string directory, string statusKey)
    {
        var tip = Loc.Format("agent.account.tip", name, directory);
        return owner.KnownLoginStatus(llm, statusKey) is { } status ? tip + "\n" + status.Text : tip;
    }

    /// <summary>The entry for the tab's agent and account; choosing one sets <see cref="Llm"/> and then <see cref="Account"/>.</summary>
    public AgentChoice? SelectedAgentChoice
    {
        get
        {
            var choices = AgentChoices;
            return choices.FirstOrDefault(c => c.Llm == _llm && c.AccountId == _account) ?? choices.FirstOrDefault(c => c.Llm == _llm);
        }
        set
        {
            if (value is null) return;
            // An agent change resets the account to the default one (see Llm); the entry then names the account to use.
            Llm = value.Llm;
            Account = value.AccountId;
            Raise(nameof(SelectedAgentChoice));
        }
    }

    /// <summary>The chosen account's name; empty for the default account, so only a non-default login is called out.</summary>
    public string AccountLabel => _account == "" ? (_owner.HasDefaultAccountName(_llm) ? _owner.DefaultAccountName(_llm) : "")
        : Accounts.Find(_owner.AccountsFor(_llm), _llm, _account)?.Name ?? _account;
    public bool HasAccount => AccountLabel != "";
    internal void AccountsChanged()
    {
        foreach (var n in new[] { nameof(SelectedAgentChoice), nameof(AccountLabel), nameof(HasAccount), nameof(PeekHeader), nameof(HasMeterRows), nameof(HasUsageMeters), nameof(StatusIndicatorText), nameof(HasStatusIndicatorText), nameof(SessionMeterText), nameof(WeekMeterText) }) Raise(n);
        // Replacing the Agent box's items while it commits a selection re-enters it; refresh them afterwards (see Llm).
        AccountQuotaChoiceChanged();
        ChoiceChanged();
    }

    public string Directory
    {
        get => Parent?.Directory ?? _directory;
        set
        {
            if (IsSubTab || !Set(ref _directory, value)) return;
            _owner.CheckOrkester(this);
            _owner.CheckCommands(this);
            foreach (var child in _owner.Tabs.Where(t => t.Parent == this))
            {
                child.Raise(nameof(Directory));
                _owner.CheckOrkester(child);
                _owner.CheckCommands(child);
            }
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!Set(ref _enabled, value)) return;
            Raise(nameof(RowOpacity));
            Raise(nameof(UsageOpacity));
            Raise(nameof(WillStart));
            Raise(nameof(OpenTip));
            _owner.TabsChanged();
        }
    }

    /// <summary>
    /// The user ticked the row's checkbox. Without a running session it only joins the next Start, as before; while a session
    /// runs (#339) a tab with no open terminal tab also starts at once through Start one tab (#198), joining the session window.
    /// A row that is starting or running starts nothing more, so a quick second tick never opens a second tab.
    /// </summary>
    public void RequestTick()
    {
        var start = StartsOnTick;
        Enabled = true;
        if (start) _owner.StartTicked(this);
    }

    /// <summary>
    /// Not resting (#272): starting, its CLI on a turn (or a one-shot run), or its agent reporting that it works. Unticking such a
    /// running tab asks first; a resting one closes at once.
    /// </summary>
    internal bool IsActiveForClose => _state is TabState.Starting
        || IsRunning && (Activity is Activity.Working or Activity.Busy || _channel.Status is { State: AgentState.Working });

    /// <summary>
    /// The user unticked the row's checkbox (#272). An open tab closes through Close all's save-and-close path, at once
    /// when it rests or its CLI ended (#423). An active one returns <see cref="UntickOutcome.Confirm"/> and keeps
    /// <see cref="Enabled"/> until <see cref="ConfirmUntick"/> or <see cref="CancelUntick"/>, so cancelling changes no config.
    /// </summary>
    public UntickOutcome RequestUntick()
    {
        if (!ClosesOnUntick || IsClosing || _owner.IsClosingAll) { Enabled = false; return UntickOutcome.Unticked; }
        if (IsActiveForClose) return UntickOutcome.Confirm;
        ConfirmUntick(force: false);
        return UntickOutcome.Closing;
    }

    /// <summary>The question was confirmed: untick and close, saving first unless <paramref name="force"/>.</summary>
    public void ConfirmUntick(bool force)
    {
        Enabled = false;
        _owner.CloseTab(this, force);
    }

    /// <summary>The question was cancelled: the box shows <see cref="Enabled"/> (still ticked) again and the tab runs on.</summary>
    public void CancelUntick() => Raise(nameof(Enabled));

    /// <summary>Unticked tabs stay editable but recede.</summary>
    public double RowOpacity => _enabled ? 1 : 0.45;

    /// <summary>Whether the directory has the shared orchestra; null until checked.</summary>
    public bool? HasOrkester
    {
        get => _hasOrkester;
        set
        {
            if (!Set(ref _hasOrkester, value)) return;
            Raise(nameof(CanOrkester));
            Raise(nameof(CanInstallOrkester));
            StartCommandChanged();
            RaiseRestart();
            _owner.OrchestraColumnChanged();
        }
    }

    public bool CanOrkester => _hasOrkester == true && IsAi;

    /// <summary>What the "Installera" link will do, for the confirmation dialog.</summary>
    public string InstallSummary => Loc.Format("confirm.summary", Llm,
        Model == Catalog.StandardModel ? Loc.Get("confirm.summary.standardModel") : Loc.Format("confirm.summary.model", Model));
    public string InstallTitle => Loc.Format("confirm.heading", Name);
    public string InstallButton => Loc.Format("confirm.button", Loc.Display("llm", Llm));
    /// <summary>The install link shows on the project row only: subtabs share its folder, so one install covers them (#197).</summary>
    public bool CanInstallOrkester => _hasOrkester == false && IsAi && IsProject;

    public string Color => _owner.Theme.ColorAt(_colorIndex);
    internal int ColorIndex => _colorIndex;
    public IBrush ColorBrush => new SolidColorBrush(Avalonia.Media.Color.Parse(Color));

    /// <summary>Called when the theme changes.</summary>
    public void RaiseColor()
    {
        Raise(nameof(Color));
        Raise(nameof(ColorBrush));
        Raise(nameof(GroupColorBrush));
        if (IsProject) foreach (var child in _owner.Tabs.Where(t => t.Parent == this)) child.Raise(nameof(GroupColorBrush));
    }

    private static int LegacyIndex(string color, int fallback)
    {
        var i = Catalog.Themes[0].Colors.ToList().FindIndex(p => string.Equals(p, color, StringComparison.OrdinalIgnoreCase));
        return i >= 0 ? i : fallback;
    }

    /// <summary>Example shown in an empty directory field.</summary>
    public string DirectoryHint => Loc.Get(OperatingSystem.IsWindows() ? "dir.hint" : "dir.hint.unix");
    public IReadOnlyList<string> Llms
    {
        get
        {
            var status = _owner.Setup.Status;
            if (!status.Checked) return Catalog.Llms;
            var list = status.Clis.Where(c => c.Installed).Select(c => c.Cli).ToList();
            if (!list.Contains(_llm) && _llm != Catalog.ShellOnly)
                list.Add(_llm);
            list.Add(Catalog.ShellOnly);
            return list;
        }
    }
    public void RaiseLlms()
    {
        Raise(nameof(Llms));
        Raise(nameof(AgentChoices));
        Raise(nameof(SelectedAgentChoice));
        foreach (var n in new[] { nameof(HasPeekLimit), nameof(PeekLimitWarn), nameof(PeekLimitRows), nameof(PeekLimitAge), nameof(HasPeekLimitAge), nameof(PeekLimitName), nameof(PeekResetsText), nameof(HasPeekResets), nameof(PeekResetHint), nameof(HasPeekResetHint), nameof(HasPeekBlock), nameof(StatusActionName), nameof(StatusDisplay), nameof(PeekLimitMissing), nameof(HasPeekLimitMissing),
            nameof(PeekUsage), nameof(HasPeekUsage), nameof(PeekUsageSpan), nameof(PeekUsageBurn), nameof(HasPeekUsageBurn), nameof(PeekUsageUnusual), nameof(HasPeekUsagePending) }) Raise(n);
        RaiseCreditsPeek();
        RaiseStatusIndicator();
        _owner.ModelGaugesChanged();
    }
    public IReadOnlyList<string> Models => Catalog.ModelsFor(_llm);
    public void RaiseModels() => Raise(nameof(Models));
    public bool IsAi => _llm != Catalog.ShellOnly;

    public string Llm
    {
        get => _llm;
        set
        {
            if (value is null || value == _llm) return;
            RememberModel();
            RememberEffort();
            if (!Set(ref _llm, value)) return;
            // Replacing ItemsSource during ComboBox selection re-enters its binding and restores the old item.
            // Refresh after the selection commits, including removal of a previously selected missing CLI.
            Dispatcher.UIThread.Post(RaiseLlms);
            Raise(nameof(Models));
            Raise(nameof(IsAi));
            Raise(nameof(CanOrkester));
            Raise(nameof(CanInstallOrkester));
            _owner.CheckCommands(this);
            StartCommandChanged();
            _owner.OrchestraColumnChanged();
            _owner.SetupRowsChanged();
            // Another CLI's model id rarely fits; fall back to its default. An account belongs to one agent (#186).
            // The model last used with the new agent comes back (#257); without one, keep a model it offers or use the default.
            if (_account != "" && _owner.AccountsFor(value).All(a => a.Id != _account)) Account = "";
            if (RecalledModel(value, _account) is { } recalled) ApplyRecalledModel(recalled);
            else if (!Catalog.ModelsFor(value).Contains(Model)) ApplyRecalledModel(Catalog.StandardModel);
            if (RecalledEffort(value, _account) is { } recalledEffort) ApplyRecalledEffort(recalledEffort);
            else if (!Catalog.EffortsFor(value).Contains(Effort)) ApplyRecalledEffort(Catalog.StandardEffort);
            AccountsChanged();
            ChoiceChanged();
        }
    }

    public void NextColor()
    {
        _colorIndex = (_colorIndex + 1) % _owner.Theme.Colors.Count;
        RaiseColor();
    }

    /// <summary>
    /// The saved choice keeps Orkester even while the directory lacks the orchestra;
    /// a launch only sends /orkester where it exists.
    /// </summary>
    // Monitoring: set once the tab has been started from this window.
    private TabState? _state;
    private int? _rc;
    private Activity _activity;
    private long? _watchingSince;
    private long? _clearedAt;
    private bool _pending;
    private IReadOnlyList<string> _denied = [];
    internal long MaintenanceCloseVersion { get; set; }
    internal TabConfig? LaunchedAs
    {
        get => _launchedAs;
        set
        {
            if (ReferenceEquals(_launchedAs, value)) return;
            var llmChanged = _launchedAs?.Llm != value?.Llm;
            _launchedAs = value;
            Raise(nameof(Activity));
            Raise(nameof(StatusText));
            Raise(nameof(PeekLimitMissing));
            Raise(nameof(HasPeekLimitMissing));
            RaiseRestart();
            if (llmChanged) _owner.RefreshConversationChoices();
            _owner.UpdateQuotaNotices();
        }
    }
    private TabConfig? _launchedAs;
    /// <summary>The session the tab's log is in; an earlier BoosterAI run's for a tab found running at start.</summary>
    internal TabSession? Session
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            RetireMonitorSource();
        }
    }
    private TabTrack? _track;
    internal TabTrack? Track
    {
        get => _track;
        set
        {
            if (!Set(ref _track, value)) return;
            RetireMonitorSource();
            TitleWritten = null;
            WindowClosed = false;
            _restartQueued = false;
            // A new track is a new events file (#249): the old tab's status and questions are gone with it.
            SetChannel(TabChannelState.Empty);
            SaveNotice = null;
            RaiseRemoveSubTab();
            RaisePreview();
            (Parent ?? this).GroupChanged();
        }
    }
    internal string? TrackId => Track?.Id;

    /// <summary>
    /// An in-place restart of the same track (bs_next) started the CLI with <paramref name="flags"/> (#291): the track keeps its
    /// files, so its status, questions and save notice stay, but what depends on the flags (the save notice's route) follows them.
    /// </summary>
    internal void Restarted(TabTrack flags)
    {
        if (_track is { } current && current.Id == flags.Id && current != flags) _track = flags;
    }
    /// <summary>
    /// The terminal window this tab was in has been closed (#283), while its shell may still look alive for a while: the
    /// status poll shows it as closed so Start counts it. A new track (the next launch) clears it.
    /// </summary>
    internal bool WindowClosed { get; set; }
    /// <summary>The name last written to the track's title file (#281); the status poll rewrites it after a rename.</summary>
    internal string? TitleWritten { get; set; }
    internal DateTime LaunchedAt { get; set; }
    /// <summary>The tab's shell, from its log; what an in-place restart stops the foreground of.</summary>
    internal int? ShellPid { get; set; }
    internal void RaiseRestartTip() => RaiseRestart();

    /// <summary>Screenshots only: back to never opened (no status, no launch).</summary>
    internal void ResetSampleState()
    {
        LaunchedAs = null;
        _state = null;
        foreach (var n in new[] { nameof(HasStatus), nameof(UsageOpacity), nameof(IsRunning), nameof(IsAlive), nameof(OpenTip), nameof(WillStart), nameof(StatusText), nameof(StatusBrush) }) Raise(n);
        RaiseRestart();
        RaisePreview();
    }

    public bool HasStatus => _state is not null;
    // Boost takes the dot's place in the row and terminal header. Keep any adjacent status text actionable.
    public bool ShowPerformanceIndicator => HasStatus && !IsBoosted;
    public bool ShowStatusPeek => HasStatus && (ShowPerformanceIndicator || HasStatusIndicatorText || HasStatusDiff);
    /// <summary>The polled state as is (null: never opened); <see cref="MainViewModel.TabsChanged"/> compares it between polls (#498).</summary>
    internal TabState? CurrentState => _state;
    internal bool HasOpenTerminal => Track is not null && _state is not null and not (TabState.Closed or TabState.Lost);
    /// <summary>
    /// A click on the row's Project cell opens the tab's CLI window inside BoosterAI (#367): its hand cursor and its hover preview of
    /// the tab's screen (#429) follow this.
    /// </summary>
    public bool OpensTerminal => HasOpenTerminal;
    public bool IsRunning => _state is TabState.Running;
    /// <summary>The tab has a terminal tab to switch to (#213): its shell lives, even when the CLI in it has ended.</summary>
    public bool CanShowTerminal => TerminalFocus.Supported && CanShowTerminalState;
    internal bool CanShowTerminalState => _state is TabState.Starting or TabState.Running or TabState.CliExited or TabState.CliMissing;
    /// <summary>Whether this platform offers the row menu's Show in terminal at all (#253); live rows enable it.</summary>
    public static bool ShowTerminalOffered => TerminalFocus.Supported;
    /// <summary>The grip's help text while the row shows its terminal tab on a click or Enter (#253), for screen readers.</summary>
    public string? ShowTerminalHelp => CanShowTerminal ? Loc.Format("tab.show.help", Name) : null;
    private string? _showTerminalProblem;
    /// <summary>
    /// Why the last Show in terminal did not show this tab (#341), shown in its status popup, which then opens; null otherwise.
    /// The popup clears it when it closes, and a later successful show clears it too.
    /// </summary>
    public string? ShowTerminalProblem
    {
        get => _showTerminalProblem;
        internal set
        {
            if (_showTerminalProblem == value) return;
            _showTerminalProblem = value;
            Raise();
            Raise(nameof(HasShowTerminalProblem));
        }
    }
    public bool HasShowTerminalProblem => ShowTerminalProblem is not null;
    /// <summary>The wt.exe command that switches to this tab's terminal tab, or null when it cannot be built.</summary>
    internal TerminalFocus.Command? ShowTerminalCommand => _owner.FocusCommand(this);
    /// <summary>Started or running: Start leaves it alone rather than opening a duplicate.</summary>
    public bool IsAlive => _state is TabState.Running or TabState.Starting;
    /// <summary>
    /// Unticking closes a starting or running tab, including one whose CLI ended and whose tracked shell still waits in
    /// bs_shell's idle child (#423).
    /// </summary>
    internal bool ClosesOnUntick => IsAlive
        || Track is not null && _state is TabState.CliExited or TabState.CliMissing or TabState.Denied;

    /// <summary>
    /// The CLI is working on a turn; a one-shot run is busy until it exits, except while it watches (a turn
    /// ended, the CLI lives on and has written nothing since).
    /// </summary>
    public Activity Activity => StartCommands.RunsOnce(LaunchedAs) && IsRunning && _activity != Activity.Watching
        ? Activity.Busy : _activity;

    /// <summary>The LLM, model or effort differs from what the running tab was started with.</summary>
    public bool IsChanged => IsRunning && LaunchedAs is { } l && l.Llm != Catalog.ShellOnly
        && (l.Llm != Llm || l.Model != (string.IsNullOrWhiteSpace(Model) ? Catalog.StandardModel : Model)
            || Catalog.DisplayEffort(l.Llm, l.Effort) != Catalog.DisplayEffort(Llm, Effort)
            || (Llm == "claude" && AdvisorDiffers(l))
            || l.AccountDirectory != AccountDirectory
            || l.CompactTokens != _owner.CompactTokens(Llm, Model, Orkester && CanOrkester, AccountDirectory));
    /// <summary>The chosen account's directory as a launch passes it; null for the default account.</summary>
    private string? AccountDirectory => _owner.AccountDirectory(_llm, _account);
    /// <summary>
    /// The advisor a restart would pass differs from the running one (#303: compared as passed, so an Opus tab, which never gets one,
    /// is not marked by a change of the global setting). A pre-upgrade Standard launch may still inherit an advisor until it is restarted.
    /// </summary>
    private bool AdvisorDiffers(TabConfig l) =>
        l.Advisor?.Trim().Equals(Catalog.StandardModel, StringComparison.OrdinalIgnoreCase) == true
        || AdvisorPolicy.Effective(l.Llm, l.Model, l.Advisor)
            != AdvisorPolicy.Effective(Llm, string.IsNullOrWhiteSpace(Model) ? Catalog.StandardModel : Model, _owner.ClaudeAdvisor);

    /// <summary>How long a restart may wait for the new CLI's cli-start (#310): an in-place one, as Launcher.WakeIdleSeconds plus a margin.</summary>
    internal static readonly TimeSpan RestartInPlaceLimit = TimeSpan.FromSeconds(Launcher.WakeIdleSeconds + 5);
    /// <summary>
    /// A reopened tab opens a terminal window or tab, wakes WSL and may update the CLI before it starts: longer than the 45 s
    /// <see cref="TabStatus.StartTimeout"/> that a tab without a shell gets, so that verdict comes first.
    /// </summary>
    internal static readonly TimeSpan RestartReopenLimit = TimeSpan.FromSeconds(60);
    /// <summary>
    /// How long a restart waits while the tab updates its CLI first (#364): bs_update's wait for another tab's update and the
    /// update itself, plus a margin for its version checks. Counted from the poll that first sees the update, not the request.
    /// </summary>
    internal static readonly TimeSpan RestartUpdateLimit = TabStatus.UpdateDeadline;

    private DateTime? _restartingSince;
    private DateTime? _restartUpdateSeen;
    private TimeSpan _restartLimit;
    private long? _restartBaseline;
    private TabState? _restartFromState;
    /// <summary>
    /// A restart was requested (#310) and the new CLI has not logged its cli-start yet: the row says "Restarting…" instead of
    /// offering ↻ and Continue again. It ends at the new cli-start, on a failure or at the limit (<see cref="MainViewModel.AdvanceRestart"/>).
    /// </summary>
    public bool Restarting => _restartingSince is not null;
    /// <summary>The latest cli-start the poll saw (null: none); what an in-place restart waits to change.</summary>
    internal long? CliStartAt => _inputLog?.CliStartAt;

    /// <summary>A restart is requested: waits for a cli-start other than <paramref name="baseline"/> for at most <paramref name="limit"/>.</summary>
    internal void BeginRestart(TimeSpan limit, long? baseline, DateTime nowUtc)
    {
        _restartingSince = nowUtc;
        _restartUpdateSeen = null;
        _restartLimit = limit;
        _restartBaseline = baseline;
        _restartFromState = _state;
        RaiseRestarting();
    }

    internal void EndRestart()
    {
        if (_restartingSince is null) return;
        _restartingSince = null;
        RaiseRestarting();
    }

    /// <summary>What a poll of the tab's log says about the restart under way.</summary>
    internal RestartProgress CheckRestart(TabState state, TabLog? log, DateTime nowUtc)
    {
        if (_restartingSince is not { } since) return RestartProgress.None;
        if (log?.CliStartAt is { } started && started != _restartBaseline) return RestartProgress.Started;
        // The shell updates the CLI before it starts it (#364), or waits for another tab's update: that may take minutes, so the
        // restart waits for it as long as the shell lives, up to the update's own limits. Its end gives the start the usual limit.
        if (log?.UpdatingSince is not null && state is not (TabState.Closed or TabState.Lost))
        {
            _restartUpdateSeen ??= nowUtc;
            return nowUtc - _restartUpdateSeen.Value >= RestartUpdateLimit ? RestartProgress.TimedOut : RestartProgress.None;
        }
        if (_restartUpdateSeen is not null)
        {
            _restartUpdateSeen = null;
            _restartingSince = since = nowUtc;
        }
        // The tab is gone or never came up: its own state says so; a state it was already in when the restart began says nothing,
        // and neither does an earlier CLI's exit while the shell already runs the queued restart (next-start, #364).
        if (state != _restartFromState && (state is TabState.Closed or TabState.Lost
            || log?.NextAt is null && state is TabState.NotStarted or TabState.CliMissing or TabState.Denied))
            return RestartProgress.Failed;
        return nowUtc - since >= _restartLimit ? RestartProgress.TimedOut : RestartProgress.None;
    }

    /// <summary>
    /// The tab's shell runs the steps before its CLI (#364): the logo or the CLI update, before the first cli-start. Nothing runs
    /// that an in-place restart could replace yet, and stopping the update would only make the restart run it again.
    /// </summary>
    internal static bool BeforeCli(TabLog? log) => log is { Pid: not null, CliStarted: false, CliExit: null, Exited: false };

    private bool _restartQueued;
    private long? _restartQueuedBaseline;
    /// <summary>
    /// BoosterAI queued an in-place restart into this tab's shell (#364) whose CLI has not started yet (a cli-start other than the one
    /// it replaces). While the shell lives, a retry waits for it instead of opening the row in a second tab. A new track clears it.
    /// </summary>
    internal bool RestartQueued => _restartQueued;
    /// <summary>A mirror log for the CLI that a pending restart is replacing.</summary>
    internal bool IsRestartBaseline(TabLog log) =>
        Restarting && log.CliStartAt == _restartBaseline || _restartQueued && log.CliStartAt == _restartQueuedBaseline;
    /// <summary>The tab is starting up (before its shell or CLI has logged cli-start) (#412).</summary>
    internal bool IsStarting => _state == TabState.Starting || BeforeCli(_inputLog);
    /// <summary>
    /// The tab's shell is currently running an automatic CLI update before starting the agent (#412): its update-start is not yet
    /// followed by update-end, the CLI's start or exit, or the shell's exit, the shell is not gone (an earlier CLI's exit is not the
    /// end: an in-place restart updates after it, <see cref="CheckRestart"/>), and the update has not outlived
    /// <see cref="TabStatus.UpdateDeadline"/> (#586: a lost update-end never keeps the tab on "Updating agent" for good).
    /// </summary>
    internal bool IsUpdatingCli => UpdatingAt(DateTime.UtcNow);
    internal bool UpdatingAt(DateTime nowUtc) => _inputLog?.UpdatingSince is not null && _updateSeen is { } seen
        && _state is not (TabState.Closed or TabState.Lost)
        && nowUtc - seen < TabStatus.UpdateDeadline;
    /// <summary>How long the running CLI update has been seen (#586: the loading splash shows it), or null when none runs.</summary>
    internal TimeSpan? UpdateElapsed(DateTime nowUtc) =>
        UpdatingAt(nowUtc) && _updateSeen is { } seen ? nowUtc - seen < TimeSpan.Zero ? TimeSpan.Zero : nowUtc - seen : null;
    // The poll that first saw the current update-start, on this machine's clock (the log's time is the tab's Linux clock, #190),
    // like the restart verdict's _restartUpdateSeen.
    private DateTime? _updateSeen;
    private long? _updateSeenFor;
    /// <summary>The tab reached a stopped/failed state where no mirror is expected unless a restart is under way (#412).</summary>
    internal bool IsTerminalFailure => _state is TabState.CliExited or TabState.CliMissing or TabState.Closed or TabState.Lost or TabState.Denied or TabState.NotStarted;
    internal bool IsShellLost => _state == TabState.Lost;
    internal void QueuedRestart(long? baseline)
    {
        _restartQueued = true;
        _restartQueuedBaseline = baseline;
        Raise(nameof(Restarting));
    }
    internal void ClearQueuedRestart()
    {
        if (!_restartQueued) return;
        _restartQueued = false;
        Raise(nameof(Restarting));
    }

    private void RaiseRestarting()
    {
        Raise(nameof(Restarting));
        Raise(nameof(StatusText));
        Raise(nameof(StatusTip));
        Raise(nameof(StatusBrush));
        RaiseRestart();
    }

    /// <summary>"Starta om när den är ledig" is waiting for the CLI's next idle.</summary>
    public bool PendingRestart
    {
        get => _pending;
        internal set { if (Set(ref _pending, value)) RaiseRestart(); }
    }

    /// <summary>Whether the in-place restart keeps the conversation (model change on claude/codex).</summary>
    public bool RestartResumes => LaunchedAs is { } l && Launcher.CanResume(l, ToConfig(forLaunch: true))
        && !_owner.SharesConversationDirectory(this, l.Llm);

    /// <summary>A one-shot tab is "run again" rather than "open again"; a changed one restarts with the new choices.</summary>
    public string RestartTip =>
        PendingRestart ? Loc.Get("restart.pending.tip")
        : IsChanged ? Loc.Format(RestartResumes ? "restart.changed.resume.tip"
            : _owner.SharesConversationDirectory(this, Llm) ? "subtab.restart.fresh.tip" : "restart.changed.tip", Llm, ModelLabel)
        : CanReloadOrchestra ? Loc.Get("restart.orkester.tip")
        : ContinuesOnRestart ? ContinueText("restart.continue.cmd.tip", "restart.continue.tip")
        : Loc.Get(StartCommands.RunsOnce(LaunchedAs) ? "restart.once.tip"
            : LaunchedAs is { Llm: Catalog.ShellOnly } ? "restart.shell.tip" : "restart.tip");

    /// <summary>The chosen model, or "standardmodell" for the agent's default (the restart tip, the usage detail view #350).</summary>
    internal string ModelLabel => (string.IsNullOrWhiteSpace(Model) || Model == Catalog.StandardModel ? Loc.Get("restart.standardModel") : Model)
        + (Catalog.DisplayEffort(Llm, Effort) is { Length: > 0 } e ? " · " + e : "");

    public bool CanRestart => !Restarting && !IsClosing && (IsChanged || _state is TabState.Closed or TabState.CliExited or TabState.CliMissing
        or TabState.NotStarted or TabState.Lost or TabState.Denied);

    private TabLog? _inputLog;
    private DateTime? _lastInputOutput;
    internal long? OrchestraRequestedFor { get; set; }
    public bool CanReloadOrchestra => !Restarting && !IsChanged && Orkester && !_owner.IsClosingAll && !IsClosing
        && OrchestraReload.Due(LaunchedAs, _state ?? TabState.NotStarted, Activity, PendingRestart, false,
            _inputLog, _lastInputOutput, OrchestraRequestedFor, DateTime.UtcNow) is not null;
    public bool ShowReload => CanRestart || CanReloadOrchestra;
    public string ReloadName => CanReloadOrchestra ? Loc.Get("restart.orkester.name")
        : ContinuesOnRestart ? ContinueText("restart.continue.cmd.name", "restart.continue.name") : Loc.Get("restart.name");

    /// <summary>
    /// ↻ on an ended, unchanged interactive AI tab continues the conversation (#319) when it can, and sends the tab's start command
    /// into it; <see cref="CanContinueClosed"/> says whether there is one to continue. Anything else restarts as before.
    /// </summary>
    public bool ContinuesOnRestart => !IsChanged && CanContinueClosed;

    /// <summary>The start command with its arguments as the tooltip shows it (the prompt itself is built by the launcher), or null.</summary>
    private string? ContinueCommandLabel => LaunchedAs is { } l && StartCommands.Name(l) is { } name
        ? StartCommands.Arguments(l) is { Length: > 0 } args ? name + " " + args : name : null;

    private string ContinueText(string withCommand, string without) =>
        ContinueCommandLabel is { } command ? Loc.Format(withCommand, Name, command) : Loc.Format(without, Name);

    internal void RefreshInputState(TabLog? log, DateTime? lastOutput, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var wasStarting = IsStarting;
        var wasUpdating = UpdatingAt(now);
        var wasQueued = _restartQueued;
        _inputLog = log;
        CheckMonitorPrompt();
        if (log?.UpdatingSince != _updateSeenFor)
        {
            _updateSeenFor = log?.UpdatingSince;
            _updateSeen = _updateSeenFor is null ? null : now;
        }
        if (_restartQueued && log?.CliStartAt is { } started && started != _restartQueuedBaseline) _restartQueued = false;
        _lastInputOutput = lastOutput;
        if (wasStarting != IsStarting || wasUpdating != UpdatingAt(now)) Raise(nameof(IsStarting));
        if (wasQueued != _restartQueued) Raise(nameof(Restarting));
        RaiseRestart();
    }

    /// <summary>The tab's log as the latest poll read it (input readiness, idle, permission prompt, typing).</summary>
    internal TabLog? InputLog => _inputLog;

    /// <summary>Whether /clear or /compact can be typed into the tab at all, or why not (#390, #398: the terminal view's buttons).</summary>
    internal ContextCommand.Block ContextBlock => ContextCommand.Check(LaunchedAs, _state ?? TabState.NotStarted,
        IsClosing || _owner.IsClosingAll || Restarting, _inputLog);

    /// <summary>The tab is idle as its row shows it (Ledig, <see cref="ContextCommand.IsIdle"/>): a context command goes without the busy question.</summary>
    internal bool ContextIdle => ContextCommand.IsIdle(_state ?? TabState.NotStarted, Activity, AwaitingApproval, PendingRestart);

    /// <summary>Types the command of <paramref name="kind"/> into the tab (<see cref="MainViewModel.SendContextCommand"/>).</summary>
    internal bool SendContextCommand(string kind, bool interrupt) => _owner.SendContextCommand(this, kind, interrupt);

    private PendingContextCommand? _pendingContext;
    /// <summary>
    /// Rensa or Sammanfatta waits for the tab to become idle (#398, "Vänta tills ledig"): the poll sends it once then
    /// (<see cref="MainViewModel.SendContextWhenIdle"/>). One per tab; a new one replaces it.
    /// </summary>
    public PendingContextCommand? PendingContext
    {
        get => _pendingContext;
        internal set => Set(ref _pendingContext, value);
    }

    /// <summary>Queues the command of <paramref name="kind"/> until the tab is idle, for its current CLI only.</summary>
    internal void QueueContextCommand(string kind) => PendingContext = new PendingContextCommand(kind, TrackId, _inputLog?.CliStartAt);

    /// <summary>A separate action: reopen an ended interactive session with the latest conversation in its directory.</summary>
    public bool CanContinueClosed => CanRestart && !IsAlive && LaunchedAs is { } launched && Launcher.CanContinue(launched)
        && !_owner.SharesConversationDirectory(this, launched.Llm);
    /// <summary>
    /// The row's Start icon (#198): a tab this run has never opened, such as a subtab created while the others run, starts on its own,
    /// ticked or not. Once opened it has ↻ and Continue instead, so the two never show together.
    /// </summary>
    public bool CanStart => LaunchedAs is null && !IsAlive;
    /// <summary>The status column holds the status, or the Start icon for a tab that has none yet.</summary>
    public bool ShowStatusColumn => HasStatus || CanStart;
    /// <summary>The accessible name of the row's Start icon (#198): which tab it starts.</summary>
    public string StartName => Loc.Format("tab.start.name", Name);
    /// <summary>
    /// Tooltip and accessible name of the folder icon, the same in the main window and Settings → Projects (#156):
    /// it always opens the folder, in Explorer on Windows and the file manager elsewhere.
    /// </summary>
    public static string OpenFolderName => Loc.Get(OperatingSystem.IsWindows() ? "folder.open.name" : "folder.open.name.files");
    /// <summary>The row menu's Move up / Move down (#156): only where there is a neighbour to swap with.</summary>
    public bool CanMoveUp => _owner.CanMoveStep(this, -1);
    public bool CanMoveDown => _owner.CanMoveStep(this, 1);
    internal void OrderChanged()
    {
        Raise(nameof(CanMoveUp));
        Raise(nameof(CanMoveDown));
        Raise(nameof(InGroup));
        Raise(nameof(GroupTop));
        Raise(nameof(GroupBottom));
        RaiseCard();
    }
    /// <summary>The accessible name of the row's grip, which moves the row with Alt+Up/Down (#156).</summary>
    public string ReorderName => Loc.Format("tab.reorder.name", Name);

    private void ChoiceChanged()
    {
        if (!IsChanged) PendingRestart = false;
        RaiseRestart();
        Raise(nameof(StatusText));
        _owner.RefreshConversationChoices();
    }

    private void RaiseRestart()
    {
        foreach (var n in new[] { nameof(IsChanged), nameof(CanRestart), nameof(RestartResumes), nameof(RestartTip), nameof(PendingRestart), nameof(StatusActionName), nameof(CanContinueClosed), nameof(ContinuesOnRestart), nameof(CanReloadOrchestra), nameof(ShowReload), nameof(ReloadName), nameof(CanStart), nameof(ShowStatusColumn) }) Raise(n);
        RaiseStatusIndicator();
        _owner.RestartableChanged();
    }
    /// <summary>The programs of the commands agy denied (state Denied).</summary>
    internal IReadOnlyList<string> DeniedPrograms => _denied;
    private string? _closeProgress;
    /// <summary>Close all is saving and closing this tab.</summary>
    internal bool IsClosing => _closeProgress is not null;
    /// <summary>The idle period (epoch-ms of its "idle") auto-clear already asked this tab to clear.</summary>
    internal long? AutoClearRequestedFor { get; set; }
    /// <summary>The tab's CPU activity across polls (#215, TabCpu).</summary>
    internal CpuActivity Cpu { get; } = new();
    internal void SetCloseProgress(string? text)
    {
        var closing = IsClosing;
        _closeProgress = text;
        CheckMonitorPrompt();
        RaiseRestart();
        if (closing != IsClosing && MonitorFlag is not null) _owner.MonitorFlagsChanged();
        Raise(nameof(StatusText));
        Raise(nameof(StatusTip));
    }
    /// <summary>The status popup's header summary (accessible name &amp; tests): "Atlas · claude · Running" (tab, agent, status).</summary>
    public string PeekHeader => $"{Name} · {Loc.Display("llm", Llm)}{(HasAccount ? " (" + AccountLabel + ")" : "")} · {StatusText}";
    /// <summary>The header's accessible name in the performance preview and in the usage preview (#509).</summary>
    public string PeekPerformanceHeader => HasStatusText ? $"{Name} · {StatusText}" : Name;
    public string PeekUsageHeader => $"{Name} · {Loc.Display("llm", Llm)}{(HasAccount ? " (" + AccountLabel + ")" : "")}";
    /// <summary>The agent's name in the status popup header, matching the CLI view title bar (#420).</summary>
    public string PeekAgentName => Loc.Display("llm", _llm);
    /// <summary>The tab's account pill text in the status popup header, matching the CLI view title bar (#397, #420).</summary>
    public string PeekAccountText => SelectedAgentChoice is { ShowAccount: true, AccountName: { Length: > 0 } name } ? name : "";
    public bool PeekHasAccount => PeekAccountText.Length > 0;
    public string? PeekAccountTip => SelectedAgentChoice is { ShowAccount: true } choice ? choice.Tip : null;
    /// <summary>The tab's model in the status popup header, matching the CLI view title bar (#392, #420); empty for shell tabs.</summary>
    public string PeekModelText => TerminalViewModel.ModelOf(_llm, _model, _effort);
    public bool PeekHasModel => PeekModelText.Length > 0;
    public bool HasStatusText => StatusText.Length > 0;
    /// <summary>The longer explanation under the header, when the tooltip says more than the status itself.</summary>
    public string PeekDetail => StatusTip;
    public bool HasPeekDetail => StatusTip != StatusText;
    /// <summary>Narrative explanation and any quota save notice for the status popup, kept separate from <see cref="PeekLoad"/> (#420).</summary>
    public string PeekExplanation => PeekStatusExplanation.Length > 0 && PeekSaveNotice.Length > 0
        ? PeekStatusExplanation + "\n" + PeekSaveNotice : PeekStatusExplanation + PeekSaveNotice;
    /// <summary>The explanation's two halves (#509): about the status, and about the account's quota.</summary>
    public string PeekStatusExplanation => BaseStatusTip != StatusText ? BaseStatusTip : "";
    public string PeekSaveNotice => SaveNoticeLine;
    public bool HasPeekExplanation => PeekExplanation.Length > 0;
    /// <summary>Whether the status popup shows the separate load bar beneath the status header (#333, #420).</summary>
    public bool ShowPeekLoad => HasPeekLoad && !Restarting && !AwaitingApproval;

    /// <summary>The tab's account's plan limits for the status popup (#200); null for other agents and while unknown.</summary>
    private LimitIndicator? PeekLimit => _owner.LimitIndicatorOf(_llm, QuotaAccountKey ?? "\0", includeFable: UsesFableQuota, fableInfo: !UsesFableQuota);
    public bool HasPeekLimit => PeekLimit is not null;
    /// <summary>The usage chart of the tab's agent and account (#349): tabs sharing an account show the same; null without enough history.</summary>
    public UsageChartData? PeekUsage => _owner.UsageChartOf(_llm, QuotaAccountKey ?? "\0", UsesFableQuota);
    public bool HasPeekUsage => PeekUsage is not null;
    public string PeekUsageSpan => PeekUsage?.SpanText ?? "";
    /// <summary>The 5 h window's pace under the chart (#349): "5 h: 12 %/h senaste timmen · normalt 6 %/h", flagged when unusual.</summary>
    public string PeekUsageBurn => PeekUsage?.BurnText ?? "";
    public bool HasPeekUsageBurn => PeekUsageBurn.Length > 0;
    public bool PeekUsageUnusual => PeekUsage?.Burn?.Unusual == true;
    /// <summary>Limits are known but too few readings are saved for a chart yet (#349).</summary>
    public bool HasPeekUsagePending => _owner.AccountLimitsEnabled && HasPeekLimit && !HasPeekUsage;
    public bool PeekLimitWarn => PeekLimit?.Warn == true;
    /// <summary>The popup's limit table (#210): one row per window with used share and reset time.</summary>
    public IReadOnlyList<LimitRow> PeekLimitRows => [.. PeekLimit?.Visible ?? [], .. PeekMonthlyRow is { } m ? new[] { m } : []];
    public string PeekLimitAge => PeekLimit?.Age ?? "";
    public bool HasPeekLimitAge => PeekLimitAge.Length > 0;
    /// <summary>The Codex account's earned resets (#285) from the Accounts page's reading: "2 resets kvar"; empty while unknown and for other agents.</summary>
    public string PeekResetsText => _llm == "codex" && _owner.ResetsOf(_llm, QuotaAccountKey ?? "\0") is { } r ? Loc.FormatCount("account.resets", r.Available) : "";
    public bool HasPeekResets => PeekResetsText.Length > 0;
    /// <summary>
    /// With the quota used up and a reset left: where it can be used (the use itself still asks for confirmation there). On credits
    /// (#293) it says the reset saves credits, beside the popup's own "Använd reset" (<see cref="CanPeekUseReset"/>).
    /// </summary>
    public string PeekResetHint => HasPeekResets && _owner.ResetsOf(_llm, QuotaAccountKey ?? "\0") is { Available: > 0 } r
        && (r.Exhausted || PeekLimit?.Rows.Any(x => x.Known && x.Used >= 100) == true) ? Loc.Get(PeekUsingCredits ? "peek.reset.credits" : "peek.reset.hint") : "";
    public bool HasPeekResetHint => PeekResetHint.Length > 0;
    /// <summary>The popup's limit block shows with limits, resets, a monthly credit limit (#297) or any of them together.</summary>
    public bool HasPeekBlock => HasPeekLimit || HasPeekResets || HasPeekMonthly;
    public string PeekLimitName => PeekLimit?.Name is { Length: > 0 } name ? (HasPeekResets ? name + ", " + PeekResetsText : name) : PeekResetsText;
    /// <summary>
    /// Why the popup shows no plan limits for a live agy tab (#212), "" otherwise: a tab started without BoosterAI's agy settings
    /// (by a BoosterAI before #206) never saves the quota until it is restarted; one with them saves it shortly after AGY starts.
    /// </summary>
    public string PeekLimitMissing => _llm != "agy" || !_owner.AccountLimitsEnabled || PeekLimit is not null || !ShowStatusRemaining ? ""
        : Loc.Get(Session is { } session && Track is { } track && session.HasAgySettings(track.Id) ? "account.limit.missing.agy.pending" : "account.limit.missing.agy.restart");
    public bool HasPeekLimitMissing => PeekLimitMissing.Length > 0;
    /// <summary>The status indicator's accessible name: the full status (tip), with the used share when the indicator shows it (#209).</summary>
    public string StatusActionName => Loc.Format("peek.action", Name, WithRemaining(StatusTipWithoutResources) + (HasPeekResets ? ", " + PeekResetsText : ""));

    /// <summary>
    /// The full status with the used share (#207): on normal live/starting/idle tabs with a known limit
    /// "Körs · 62 % använt" / "Running · 62% used"; other rows keep their plain status. The main list shows only the
    /// compact <see cref="StatusIndicatorText"/> (#209); this text is what it stands for.
    /// </summary>
    public string StatusDisplay => WithRemaining(StatusText);

    private string WithRemaining(string status) => status is { Length: > 0 } && ShowStatusRemaining && PeekLimit is { } limit
        ? Loc.Format("tabstate.withRemaining", status, limit.UsedCaption)
        : status;

    /// <summary>
    /// The compact status column's text beside the status dot (#209): the used share of the tightest known window on
    /// live, idle, watching and starting tabs ("38 %" / "38%"), "!" on an error row so colour is not the only cue, "…" while
    /// the tab closes or waits for idle to restart, and nothing otherwise. The full status is in the popup and the accessible name.
    /// </summary>
    public string StatusIndicatorText => HasMeterRows && StatusRemainingText is not ("…" or "!") ? "" : StatusRemainingText;

    /// <summary>What <see cref="StatusIndicatorText"/> was before #313: the shared used share, "!" or "…"; it still drives the dot and the colours.</summary>
    internal string StatusRemainingText =>
        _closeProgress is not null || (_state is TabState.Running && PendingRestart) ? "…"
        : IsStatusError ? "!"
        : ShowStatusRemaining && PeekLimit is { } limit ? AnimatedRemainingShort(limit)
        : "";

    /// <summary>The usage column's opacity (#330): dimmed like the row's fields on an unticked row without a status, full while the tab has one.</summary>
    public double UsageOpacity => HasStatus ? 1 : RowOpacity;

    /// <summary>
    /// The tab's meters carry the percentages (#313): a row with usage meters shows each window's own share after its bar, so the
    /// shared text beside the dot stays only for "!" and "…" (and for a row without meters).
    /// </summary>
    public bool HasMeterRows => SelectedAgentChoice?.HasMeters == true;

    /// <summary>
    /// The terminal view's header shows the row's meters (#381) only with a known level in at least one window: an agent without
    /// limits, or one whose level is unknown or reset in every window, would show only empty tracks with dashes there.
    /// </summary>
    public bool HasUsageMeters => HasMeterRows && (MeterKnown(0) || MeterKnown(1));

    private bool MeterKnown(int row)
    {
        var meter = row == 0 ? SelectedAgentChoice?.SessionMeter : SelectedAgentChoice?.WeekMeter;
        return PeekLimit is { } l && l.Rows.Count > row ? l.Rows[row].Known && !l.Rows[row].Absent : meter is { Known: true, Absent: false };
    }

    private string LimitAnimKey(string part) => MainViewModel.LimitAnimKey(_llm, QuotaAccountKey ?? "\0", UsesFableQuota && _llm == "claude", part);

    /// <summary>The compact used share; while a change counts (#234) the current whole number on its way to the new one.</summary>
    private string AnimatedRemainingShort(LimitIndicator limit)
    {
        var key = LimitAnimKey("u");
        var now = _owner.LimitsClock();
        if (limit.UsingCredits || !_owner.LimitAnim.IsCounting(key, now)) return limit.UsedShort;
        return Loc.Format("account.limit.chip", LimitPercent.Text(Math.Round(_owner.LimitAnim.Value(key, limit.UsedPercent, now))));
    }

    /// <summary>"(-5%)" beside the compact used share after a changed reading (#234); fades out, then is empty.</summary>
    public string StatusDiffText => ShowStatusRemaining && PeekLimit is { } limit ? _owner.LimitAnim.Diff(LimitAnimKey("u"), limit.UsedPercent, _owner.LimitsClock()).Text : "";
    public double StatusDiffOpacity => ShowStatusRemaining && PeekLimit is { } limit ? _owner.LimitAnim.Diff(LimitAnimKey("u"), limit.UsedPercent, _owner.LimitsClock()).Opacity : 0;
    public bool HasStatusDiff => StatusDiffText.Length > 0;

    /// <summary>The tab's two meters in the usage column (#202, #219, #309, #330), counting from the old to the new level after a changed reading (#234).</summary>
    public double SessionMeterValue => MeterValue(0, "s");
    public double WeekMeterValue => MeterValue(1, "w");

    /// <summary>
    /// Each meter's own used share after its bar (#313), "62 %" (sv) / "62%" (en), counting with the bar (#234); "–" for a window without
    /// a known level (#219) and empty for one the agent does not have (#231). On a credits row (#293) a used-up window reads "100 %".
    /// </summary>
    public string SessionMeterText => MeterText(0, "s");
    public string WeekMeterText => MeterText(1, "w");

    private string MeterText(int row, string part)
    {
        var meter = row == 0 ? SelectedAgentChoice?.SessionMeter : SelectedAgentChoice?.WeekMeter;
        var known = PeekLimit is { } l && l.Rows.Count > row ? l.Rows[row].Known : meter?.Known == true;
        var absent = PeekLimit is { } a && a.Rows.Count > row ? a.Rows[row].Absent : meter?.Absent == true;
        if (absent) return "";
        if (!known) return "\u2013";
        return Loc.Format("account.limit.chip", LimitPercent.Text(Math.Round(MeterValue(row, part))));
    }

    private double MeterValue(int row, string part)
    {
        if (PeekLimit is not { } l || l.Rows.Count <= row || !l.Rows[row].Known) return part == "s" ? SelectedAgentChoice?.SessionMeterPercent ?? 0 : SelectedAgentChoice?.WeekMeterPercent ?? 0;
        return _owner.LimitAnim.Value(LimitAnimKey(part), LimitMeter.From(l.Rows[row]).Percent, _owner.LimitsClock());
    }

    /// <summary>One frame of a limit change animation (#234).</summary>
    internal void RaiseLimitAnimation()
    {
        foreach (var n in new[] { nameof(StatusIndicatorText), nameof(StatusDiffText), nameof(StatusDiffOpacity), nameof(HasStatusDiff), nameof(SessionMeterValue), nameof(WeekMeterValue), nameof(SessionMeterText), nameof(WeekMeterText) }) Raise(n);
    }
    public bool HasStatusIndicatorText => StatusIndicatorText.Length > 0;
    /// <summary>A failed row: the CLI exited with an error, is missing, did not start, was denied or the tab was lost (#209).</summary>
    public bool IsStatusError => _closeProgress is null && !Restarting && (IsExitError || _state is TabState.CliMissing or TabState.NotStarted or TabState.Lost or TabState.Denied);
    /// <summary>The used share is shown in the warning colour from <see cref="LimitIndicator.WarnAt"/> percent used.</summary>
    public bool StatusIndicatorWarn => !IsStatusError && StatusRemainingText.Length > 0 && StatusRemainingText != "…" && PeekLimit?.Warn == true;

    private void RaiseStatusIndicator()
    {
        foreach (var n in new[] { nameof(StatusIndicatorText), nameof(HasStatusIndicatorText), nameof(IsStatusError), nameof(StatusIndicatorWarn), nameof(StatusActionName),
            nameof(StatusDiffText), nameof(StatusDiffOpacity), nameof(HasStatusDiff), nameof(SessionMeterValue), nameof(WeekMeterValue), nameof(SessionMeterText), nameof(WeekMeterText), nameof(HasMeterRows), nameof(HasUsageMeters), nameof(StatusDot), nameof(StatusDotFilled), nameof(StatusDotRing), nameof(StatusDotDiamond), nameof(StatusSpinner), nameof(StatusSpins), nameof(StatusDotSize), nameof(StatusDiamondSize),
            nameof(StatusLevel), nameof(StatusLevelLow), nameof(StatusLevelMedium), nameof(StatusLevelHigh), nameof(StatusDotSpin), nameof(StatusArc), nameof(StatusArc2), nameof(StatusArc3), nameof(StatusArcSplit), nameof(StatusArcThree), nameof(StatusArcBrush), nameof(StatusArcBrush2), nameof(StatusArcBrush3),
            nameof(PeekLoad), nameof(HasPeekLoad), nameof(StatusTip) }) Raise(n);
        Raise(nameof(StatusIndicatorCredits));
    }

    /// <summary>
    /// The status dot's shape (#222), so the compact column tells the states apart without colour alone: an error, a closed tab
    /// or a plan limit in the warning range is a diamond; a live tab that works (a turn or CPU activity, #215) is a filled dot
    /// inside a turning arc (#308); a tab that waits for input is a ring; anything else (starting, watching, unknown) a plain dot.
    /// </summary>
    public StatusDotKind StatusDot =>
        _state is null ? StatusDotKind.Plain
        : _closeProgress is not null || Restarting || (_state is TabState.Running && PendingRestart) ? StatusDotKind.Plain
        : IsStatusError || _state is TabState.Closed || StatusIndicatorWarn ? StatusDotKind.Warn
        // A permission prompt waits for the user (#295): a ring, as a tab that waits for input, in its own colour.
        : AwaitingApproval ? StatusDotKind.Idle
        : _state is TabState.Running && Activity is Activity.Busy or Activity.Working ? StatusDotKind.Working
        : (_state is TabState.Running && Activity == Activity.Idle) || (_state is TabState.CliExited && _rc == 0) ? StatusDotKind.Idle
        : StatusDotKind.Plain;
    public bool StatusDotFilled => StatusDot is StatusDotKind.Plain or StatusDotKind.Working;
    public bool StatusDotRing => StatusDot == StatusDotKind.Idle;
    public bool StatusDotDiamond => StatusDot == StatusDotKind.Warn;
    /// <summary>
    /// A working tab's dot sits inside an arc (#308) whose length shows how hard it works (<see cref="StatusDotSpin"/>). A tab that
    /// works close to its plan limit keeps the warning diamond and gets the arc too, so the warning never hides that it works.
    /// </summary>
    public bool StatusSpinner => StatusDot == StatusDotKind.Working
        || (StatusDot == StatusDotKind.Warn && StatusIndicatorWarn && _state is TabState.Running && !AwaitingApproval && Activity is Activity.Busy or Activity.Working);
    /// <summary>The arc turns, or stands still when the system turned animations off (<see cref="Motion"/>); nothing else moves.</summary>
    public bool StatusSpins => StatusSpinner && SpinAnimates;
    /// <summary>The filled dot: smaller inside a working tab's arc, so a gap separates them; the plain 9 px dot otherwise.</summary>
    public double StatusDotSize => StatusSpinner ? DotSpin.DotSize : 9;
    /// <summary>The diamond: smaller inside the arc of a tab that works close to its limit, 10 px otherwise.</summary>
    public double StatusDiamondSize => StatusSpinner ? DotSpin.DotSize + 1 : 10;
    private CpuLevel? _cpuLevel;
    /// <summary>How hard a working tab works (#286): its CPU level, Medium while no CPU reading is there.</summary>
    public CpuLevel StatusLevel => _cpuLevel ?? CpuLevel.Medium;
    public bool StatusLevelLow => StatusLevel == CpuLevel.Low;
    public bool StatusLevelMedium => StatusLevel == CpuLevel.Medium;
    public bool StatusLevelHigh => StatusLevel == CpuLevel.High;
    /// <summary>The working arc's length and pace at <see cref="StatusLevel"/>.</summary>
    public DotSpin StatusDotSpin => DotSpin.For(StatusLevel);
    /// <summary>The resources the working arc colours (#322): CPU at Medium or High, memory when heavy, GPU when heavy (#335).</summary>
    public TabResources StatusResources => StatusSpinner ? TabCpu.ResourcesOf(_cpuLevel, _memoryHigh, _gpuHigh) : TabResources.None;
    /// <summary>The heavy resources in the arc's fixed order, CPU, memory, GPU (#322, #335), with their brush keys.</summary>
    internal IReadOnlyList<string> ArcBrushKeys
    {
        get
        {
            var r = StatusResources;
            var keys = new List<string>(3);
            if (r.HasFlag(TabResources.Cpu)) keys.Add("ResourceCpuBrush");
            if (r.HasFlag(TabResources.Memory)) keys.Add("ResourceMemoryBrush");
            if (r.HasFlag(TabResources.Gpu)) keys.Add("ResourceGpuBrush");
            return keys;
        }
    }
    /// <summary>
    /// With two or three heavy resources the arc is as many equal segments, in the order CPU, memory, GPU (clockwise from the
    /// start); its length and pace stay those of the level.
    /// </summary>
    public bool StatusArcSplit => ArcBrushKeys.Count >= 2;
    public bool StatusArcThree => ArcBrushKeys.Count == 3;
    public Geometry StatusArc => ArcBrushKeys.Count is var n && n >= 2 ? StatusDotSpin.Segment(0, n) : StatusDotSpin.Arc;
    public Geometry StatusArc2 => StatusDotSpin.Segment(1, Math.Max(2, ArcBrushKeys.Count));
    public Geometry StatusArc3 => StatusDotSpin.Segment(2, 3);
    /// <summary>The arc's colour (#322): the resource's own, the status colour when none is heavy; the first segment's when split.</summary>
    public IBrush StatusArcBrush => ThemeBrushes.Get(ArcBrushKeys.FirstOrDefault() ?? StatusBrushKey);
    public IBrush StatusArcBrush2 => ThemeBrushes.Get(ArcBrushKeys.ElementAtOrDefault(1) ?? "ResourceMemoryBrush");
    public IBrush StatusArcBrush3 => ThemeBrushes.Get(ArcBrushKeys.ElementAtOrDefault(2) ?? "ResourceGpuBrush");
    private double? _cpuShare;
    private long? _memoryBytes;
    private bool _memoryHigh;
    private double? _gpuShare;
    private bool _gpuHigh, _gpuWholeWsl;
    /// <summary>The heavy resources by name (#322), so the arc's colour is never the only signal: "CPU 85 % av en kärna, minne 6,1 GB"; empty when none is.</summary>
    public string ResourceList
    {
        get
        {
            var resources = StatusResources;
            var parts = new List<string>();
            if (resources.HasFlag(TabResources.Cpu)) parts.Add(Loc.Format("tabstate.resource.cpu", Math.Round((_cpuShare ?? 0) * 100)));
            if (resources.HasFlag(TabResources.Memory)) parts.Add(Loc.Format("tabstate.resource.memory", Loc.Number((_memoryBytes ?? 0) / (double)(1L << 30), "0.0")));
            // #335: on Windows the figure is all of WSL's GPU use, and the text says so.
            if (resources.HasFlag(TabResources.Gpu))
                parts.Add(Loc.Format(_gpuWholeWsl ? "tabstate.resource.gpuWsl" : "tabstate.resource.gpu", Math.Round((_gpuShare ?? 0) * 100)));
            return string.Join(", ", parts);
        }
    }
    /// <summary>
    /// The status popup's and tooltip's one load line (#333): the level and the resources behind it, the same that colour the arc
    /// (#322): "Belastning: medel · CPU 118 % av en kärna", "Belastning: hög · CPU 180 % av en kärna, minne 6,1 GB". Memory is
    /// listed when heavy whatever the CPU level; with no heavy resource only the level ("Belastning: låg"). Empty unless the tab
    /// works and a CPU reading or heavy memory is there.
    /// </summary>
    public string PeekLoad
    {
        get
        {
            if (!StatusSpinner || (_cpuLevel is null && !_memoryHigh && !_gpuHigh)) return "";
            var level = Loc.Get("tabstate.level." + StatusLevel.ToString().ToLowerInvariant());
            return ResourceList.Length > 0 ? Loc.Format("tabstate.load.with", level, ResourceList) : Loc.Format("tabstate.load", level);
        }
    }
    public bool HasPeekLoad => PeekLoad.Length > 0;
    /// <summary>
    /// The performance preview's load line (#509): every reading there is, heavy or not, with the level while the tab works:
    /// "Belastning: låg · CPU 15 % av en kärna, minne 0,5 GB". Empty without readings and while the tab restarts.
    /// </summary>
    public string PeekReadings
    {
        get
        {
            if (Restarting) return "";
            var parts = new List<string>(3);
            if (_cpuShare is { } cpu) parts.Add(Loc.Format("tabstate.resource.cpu", Math.Round(cpu * 100)));
            if (_memoryBytes is { } memory) parts.Add(Loc.Format("tabstate.resource.memory", Loc.Number(memory / (double)(1L << 30), "0.0")));
            if (_gpuShare is { } gpu) parts.Add(Loc.Format(_gpuWholeWsl ? "tabstate.resource.gpuWsl" : "tabstate.resource.gpu", Math.Round(gpu * 100)));
            if (parts.Count == 0) return PeekLoad;
            var list = string.Join(", ", parts);
            return HasPeekLoad ? Loc.Format("tabstate.load.with", Loc.Get("tabstate.level." + StatusLevel.ToString().ToLowerInvariant()), list)
                : char.ToUpperInvariant(list[0]) + list[1..];
        }
    }

    /// <summary>
    /// Takes the poll's smoothed CPU level and share (#286, CpuActivity) and the tab tree's resident memory with its heavy verdict
    /// (#322) and its smoothed GPU share with its heavy verdict and whether that share is all of WSL's (#335); null while there is
    /// no reading.
    /// </summary>
    internal void SetCpuLevel(CpuLevel? level, double? share, long? memoryBytes = null, bool memoryHigh = false,
        double? gpuShare = null, bool gpuHigh = false, bool gpuWholeWsl = false, DateTime? measuredAt = null)
    {
        var levelChanged = _cpuLevel != level || _memoryHigh != memoryHigh || _gpuHigh != gpuHigh || _gpuWholeWsl != gpuWholeWsl;
        static bool Percent(double? x, double? y) => x is { } a && y is { } b ? Math.Round(a * 100) != Math.Round(b * 100) : x != y;
        var shareChanged = Percent(_cpuShare, share) || Percent(_gpuShare, gpuShare);
        var memoryChanged = _memoryBytes is { } m && memoryBytes is { } n ? Math.Round(m / 1e8) != Math.Round(n / 1e8) : _memoryBytes != memoryBytes;
        _cpuLevel = level;
        _cpuShare = share;
        _memoryBytes = memoryBytes;
        _memoryHigh = memoryHigh;
        _gpuShare = gpuShare;
        _gpuHigh = gpuHigh;
        _gpuWholeWsl = gpuWholeWsl;
        if (levelChanged) RaiseStatusIndicator();
        else if (shareChanged || memoryChanged) { Raise(nameof(PeekLoad)); Raise(nameof(HasPeekLoad)); Raise(nameof(StatusTip)); }
        ResourceReadingAt = measuredAt ?? DateTime.UtcNow;
        Raise(ResourceReading);
    }

    /// <summary>
    /// A still screenshot shows the arc at rest rather than at an arbitrary point of its turn; <c>--anim-time</c> renders one moment
    /// of the turning arc instead (#308).
    /// </summary>
    internal static bool SpinAnimates => SpinAnimatesOverride ?? (Motion.Animate && (!Screenshot.Active || Screenshot.AnimRunning));

    /// <summary>Tests that watch the arc turn set this, since a screenshot test in the same process leaves Screenshot.Active on.</summary>
    internal static bool? SpinAnimatesOverride { get; set; }

    /// <summary>For --anim-time: the screenshot starts the arcs turning at a known moment.</summary>
    internal void RaiseStatusSpins() { Raise(nameof(StatusSpins)); Raise(nameof(BoostAnimates)); }

    private bool ShowStatusRemaining => _closeProgress is null && (Restarting || _state switch
    {
        TabState.Starting => true,
        TabState.Running => !PendingRestart && !IsChanged && !(_activity == Activity.Idle && _clearedAt is not null),
        TabState.CliExited => _rc == 0,
        _ => false,
    });

    public string StatusText => _closeProgress ?? (Restarting ? Loc.Get("tabstate.restarting") : _state switch
    {
        null => "",
        TabState.Running when AwaitingApproval => Loc.Get("tabstate.approval"),
        TabState.Running when PendingRestart => PendingSwitchText ?? Loc.Get("tabstate.waitingIdle"),
        TabState.Running when IsChanged => Loc.Get("tabstate.changed"),
        TabState.Running when Activity == Activity.Busy => Loc.Get("tabstate.busy"),
        TabState.Running when Activity == Activity.Working => Loc.Get("tabstate.working"),
        TabState.Running when Activity == Activity.Idle && _clearedAt is { } cleared => Loc.Format("tabstate.idleCleared", LocalTime(cleared)),
        TabState.Running when Activity == Activity.Idle => Loc.Get("tabstate.idle"),
        TabState.Running when Activity == Activity.Watching => Loc.Format("tabstate.watching", HumanTime.Minutes(TabStatus.WatchingMinutes(_watchingSince, DateTime.UtcNow))),
        TabState.Running => Loc.Get("tabstate.unknownActivity"),
        TabState.CliExited when _rc == 0 => Loc.Get("tabstate.idle"),
        TabState.CliExited => Loc.Format("tabstate.CliExited", _rc ?? -1),
        TabState.Denied => Loc.Format("tabstate.Denied", _denied.Count > 0 ? string.Join(", ", _denied) : "?"),
        var s => Loc.Get("tabstate." + s),
    });
    /// <summary>The status tooltip: what Watching means and when the last turn ended; otherwise the status itself. A save notice (#275) adds its line.</summary>
    public string StatusTip => StatusTipWithoutResources
        + (PeekLoad is { Length: > 0 } load && !Restarting && !AwaitingApproval ? "\n" + load : "");
    private string StatusTipWithoutResources => SaveNoticeLine is { Length: > 0 } notice ? BaseStatusTip + BoostLine + "\n" + notice : BaseStatusTip + BoostLine;
    private string BaseStatusTip => Restarting ? Loc.Get("tabstate.restarting.tip") : AwaitingApproval
        ? ApprovalDetail + "\n" + Loc.Get(CanShowTerminal ? "approval.badge.go" : "approval.badge.peek")
        : _state is TabState.Running && Activity == Activity.Watching && _watchingSince is { } since
        ? Loc.Format("tabstate.watching.tip", DayTime(since))
        : _state is TabState.Running && Activity == Activity.Idle && _clearedAt is { } cleared && _closeProgress is null
        ? Loc.Format("tabstate.idleCleared.tip", DayTime(cleared))
        : _state is TabState.Running && Activity == Activity.Working && !PendingRestart && !IsChanged && _closeProgress is null
        ? (Cpu.Busy?.Busiest is { Length: > 0 } busiest ? Loc.Format("tabstate.working.tip", busiest) : Loc.Get("tabstate.working.tip.unnamed"))
        : StatusText;

    private static string LocalTime(long epochMs) =>
        HumanTime.Clock(DateTimeOffset.FromUnixTimeMilliseconds(epochMs));
    /// <summary>A tooltip's time with its day (#208): "i dag 14:20", "i går 23:40", "fredag 10:00".</summary>
    private static string DayTime(long epochMs) => HumanTime.Day(DateTimeOffset.FromUnixTimeMilliseconds(epochMs), DateTimeOffset.UtcNow);
    /// <summary>The CLI ended with a non-zero exit code: the popup offers ↻ as its primary action.</summary>
    public bool IsExitError => !Restarting && _state is TabState.CliExited && _rc is not 0;

    /// <summary>The theme token (App.axaml) of the status dot's colour.</summary>
    public string StatusBrushKey => _state switch
    {
        _ when Restarting => "NeutralStatusBrush",
        TabState.Running when AwaitingApproval => "ApprovalDotBrush",
        TabState.Running when Activity == Activity.Watching => "InfoDotBrush",
        TabState.Running => "SuccessDotBrush",
        TabState.Starting => "NeutralStatusBrush",
        TabState.CliExited when _rc == 0 => "NeutralStatusBrush",
        TabState.Closed => "WarningDotBrush",
        _ => "DangerDotBrush",
    };

    public IBrush StatusBrush => ThemeBrushes.Get(StatusBrushKey);

    /// <summary>The theme changed: the status dot looks its colour up again.</summary>
    internal void RaiseThemeBrushes() { Raise(nameof(StatusBrush)); Raise(nameof(StatusArcBrush)); Raise(nameof(StatusArcBrush2)); }

    /// <summary>Updates the state; true when it changed.</summary>
    /// <param name="clearedAt">When auto-clear typed /clear in the current idle period (AutoClear.ClearedAt); shown in the status.</param>
    internal bool SetState(TabState state, int? rc, IReadOnlyList<string>? denied = null, Activity activity = Activity.Unknown,
        long? watchingSince = null, long? clearedAt = null)
    {
        denied ??= [];
        if (_state == state && _rc == rc && _denied.SequenceEqual(denied) && _activity == activity && _watchingSince == watchingSince && _clearedAt == clearedAt)
        {
            // The elapsed minutes of Watching, and Working's busiest process, move on without a new event.
            if (activity is Activity.Watching or Activity.Working) { Raise(nameof(StatusText)); Raise(nameof(StatusTip)); Raise(nameof(StatusActionName)); }
            return false;
        }
        var stateChanged = _state != state || _rc != rc || !_denied.SequenceEqual(denied);
        var wasWorking = Activity is Activity.Busy or Activity.Working;
        _state = state;
        _rc = rc;
        _denied = denied;
        _activity = activity;
        _watchingSince = watchingSince;
        _clearedAt = clearedAt;
        // A restart queued during startup (#614) survives Starting; every other non-running state drops it.
        if (state is not (TabState.Running or TabState.Starting)) PendingRestart = false;
        // The tab is gone: the images pasted into it through the terminal view go with it (#396).
        if (stateChanged && state is TabState.Closed or TabState.Lost && Session is { } session && TrackId is { } trackId)
            ClipboardPaste.Delete(session.Directory, trackId);
        foreach (var n in new[] { nameof(HasStatus), nameof(UsageOpacity), nameof(IsRunning), nameof(IsStarting), nameof(CanShowTerminal), nameof(ShowTerminalHelp), nameof(IsAlive), nameof(OpenTip), nameof(WillStart), nameof(Activity), nameof(StatusText), nameof(StatusTip), nameof(StatusBrush),
            nameof(IsExitError), nameof(PeekLimitMissing), nameof(HasPeekLimitMissing) }) Raise(n);
        RaisePreview();
        RaiseRemoveSubTab();
        RaiseRestart();
        (Parent ?? this).GroupChanged();
        if (_owner.HideUnchecked) _owner.TabsChanged(); // a tab that starts or stops running appears or goes (#345)
        // A closed tab's questions turn stale and its agent status is hidden (#249).
        if (stateChanged) RaiseChannel();
        if (stateChanged) RaiseApproval();
        if (stateChanged) _owner.UpdateQuotaNotices();
        if (stateChanged) _owner.RecoveredTabChanged(this);
        if (stateChanged) _owner.SessionTipsChanged();
        // Waiting or idle to working: the agent got its answer, also one typed in Windows Terminal (#707).
        if (!wasWorking && Activity is Activity.Busy or Activity.Working) AnsweredByUser();
        return stateChanged;
    }

    public TabConfig ToConfig(bool forLaunch) => new()
    {
        Id = Id, Expanded = Expanded, Name = Name.Trim(), Color = Color, ColorIndex = _colorIndex, Directory = Directory.Trim(), Enabled = Enabled,
        Llm = Llm, Model = string.IsNullOrWhiteSpace(Model) ? Catalog.StandardModel : Model,
        Effort = string.IsNullOrWhiteSpace(Effort) ? Catalog.StandardEffort : Effort,
        // The global advisor (#303) for every Claude launch, whatever the account; never saved per tab.
        Advisor = forLaunch && Llm == "claude" ? _owner.ClaudeAdvisor : null,
        Orkester = forLaunch ? Orkester && CanOrkester : Orkester,
        Command = Orkester ? "" : _command,
        CommandArgs = StartCommands.OneLine(_commandArgs),
        // Run once without a command means nothing; it is not saved, so a later command never starts as Run once by surprise.
        NonInteractive = NonInteractive && (Orkester || _command.Length > 0),
        Account = Accounts.Supports(Llm) ? _account : "",
        ModelMemory = _modelMemory.Count == 0 ? null : new Dictionary<string, string>(_modelMemory),
        EffortMemory = _effortMemory.Count == 0 ? null : new Dictionary<string, string>(_effortMemory),
        AccountDirectory = forLaunch ? AccountDirectory : null,
        CompactTokens = forLaunch ? _owner.CompactTokens(Llm, Model, Orkester && CanOrkester, AccountDirectory) : null,
    };
}

public sealed partial class MainViewModel : Observable, IDisposable
{
    internal int? KnownContextTokens(string cli, string model, string? accountDirectory = null)
    {
        if (model == Catalog.StandardModel) return null;
        if (cli == "claude") return AutoCompactModels.ClaudeContext(model);
        if (cli == "codex")
        {
            var map = accountDirectory is null ? _compactCodexModels : _compactCodexAccountModels.GetValueOrDefault(accountDirectory);
            if (map is not null && map.TryGetValue(model, out var n) && n > 0) return n;
        }
        return null;
    }

    internal Handoff.SwitchContext BuildHandoffContext(TabConfig from, TabConfig to)
    {
        string? AccountLabel(TabConfig tab)
        {
            if (!Accounts.Supports(tab.Llm)) return null;
            var extra = AccountsFor(tab.Llm);
            if (extra.Count == 0 && !HasDefaultAccountName(tab.Llm)) return null;
            return string.IsNullOrEmpty(tab.Account) ? DefaultAccountName(tab.Llm) : Accounts.Find(extra, tab.Llm, tab.Account)?.Name;
        }
        AccountLimits? LimitsOf(TabConfig tab) =>
            Accounts.Supports(tab.Llm) ? AccountsEditor(tab.Llm)?.LimitsOf(tab.AccountDirectory ?? "")
            : AccountLimitsProbe.Supports(tab.Llm) ? AgentLimitsOf(tab.Llm) : null;
        return new Handoff.SwitchContext(
            FromAccount: AccountLabel(from),
            ToAccount: AccountLabel(to),
            FromLimits: LimitsOf(from),
            ToLimits: LimitsOf(to),
            ToContextTokens: KnownContextTokens(to.Llm, to.Model, to.AccountDirectory),
            Now: LimitsClock());
    }

    /// <summary>Codex reads its model capacities from the tab's account (#186): <paramref name="accountDirectory"/>, null for the default.</summary>
    internal int? CompactTokens(string cli, string model, bool orchestra = false, string? accountDirectory = null) =>
        AutoCompactPolicy.Resolve(_cfg, cli, model, orchestra, accountDirectory is null ? _compactCodexModels
            : _compactCodexAccountModels.GetValueOrDefault(accountDirectory) ?? new Dictionary<string, int>());

    /// <summary>The agent's extra accounts from Settings (#186).</summary>
    internal string DefaultAccountName(string llm) => Accounts.DefaultName(_cfg, llm);
    internal bool HasDefaultAccountName(string llm) => Accounts.HasOwnDefaultName(_cfg, llm);
    internal bool SetDefaultAccountName(string llm, string name) => Accounts.SetDefaultName(_cfg, llm, name);
    internal IReadOnlyList<AgentAccount> AccountsFor(string llm) => Accounts.For(_cfg, llm);
    internal string? AccountDirectory(string llm, string? id) => Accounts.Find(_cfg.Accounts, llm, id)?.Directory;
    private readonly AppConfig _cfg;
    /// <summary>The config as this instance last loaded or saved it; see ConfigMerge.</summary>
    private AppConfig _saved;
    private string _status = "";
    private string? _wslHome;

    public MainViewModel(AppConfig cfg) : this(cfg, null) { }

    /// <param name="checkOrkester">False leaves <see cref="TabViewModel.HasOrkester"/> to the caller: no directory check runs, so a
    /// test that sets the value cannot have it overwritten by a check finishing in the background (#669).</param>
    internal MainViewModel(AppConfig cfg, IUpdateSteps? updateSteps, bool checkOrkester = true)
    {
        _checkOrkester = checkOrkester;
        _cfg = cfg;
        _saved = ConfigStore.Copy(cfg);
        ApplyMonitorInterval();
        Tabs = [];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in cfg.Tabs)
        {
            AddConfigured(project, null);
            var parent = Tabs[^1];
            foreach (var child in project.SubTabs) AddConfigured(child, parent);
        }
        void AddConfigured(TabConfig tab, TabViewModel? parent)
        {
            if (string.IsNullOrWhiteSpace(tab.Id) || !ids.Add(tab.Id))
            {
                tab.Id = Guid.NewGuid().ToString("N");
                ids.Add(tab.Id);
            }
            // A tab without a stored colour gets the next one (a subtab its project's), as a newly added project does.
            Tabs.Add(new TabViewModel(tab, this, parent?.ColorIndex ?? NextProjectColor()) { Parent = parent });
        }
        _projects = Tabs.Where(t => t.IsProject).ToArray();
        _visibleTabs = ShownTabs();
        OrchestraColumnChanged();
        Tabs.CollectionChanged += (_, _) => { TabsChanged(); UpdateQuotaNotices(); MonitorFlagsChanged(); };
        ApplyCurrency(); // #294: amounts follow the saved currency choice
        Update = new UpdateViewModel(cfg, Save, updateSteps);
        SystemUpdate = new SystemUpdateViewModel(cfg, Save);
        CoordinateUpdates();
        Denial = new DenialViewModel();
        Optimization = new OptimizationViewModel(cfg);
        Optimization.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(OptimizationViewModel.IsLinux)) return;
            Raise(nameof(ShowWslText));
            Raise(nameof(ShowWslTip));
        };
        if (!cfg.ShowWsl && TerminalHider.Supported) TerminalHider.Resume(); // the ghost window (#393): hidden from the start
        Converters.IsCliMissing = cli => Setup.Status.Checked && Setup.Status.Cli(cli)?.Installed == false;
        Setup.OnStatusChanged = () =>
        {
            ModelGaugesChanged();
            foreach (var t in Tabs) t.RaiseLlms();
        };
        Setup.ConfigureCompact(CompactEditor);
        Setup.ConfigureAccounts(AccountsEditor);
        WatchBanners();
        // The first setup check is StartSetupChecks's (one run at startup, #494); only a changed distribution asks for another.
        InitTask = InitAsync(checkSetup: false);
    }

    public ObservableCollection<TabViewModel> Tabs { get; }

    /// <summary>The theme changed: brushes looked up from theme tokens are fetched again.</summary>
    internal void RaiseThemeBrushes()
    {
        foreach (var tab in Tabs) tab.RaiseThemeBrushes();
    }
    private IReadOnlyList<TabViewModel> _projects = [];
    public IReadOnlyList<TabViewModel> Projects => _projects;
    private IReadOnlyList<TabViewModel> _visibleTabs = [];
    public IReadOnlyList<TabViewModel> VisibleTabs => _visibleTabs;
    public bool IsWindows => OperatingSystem.IsWindows();
    /// <summary>Linux proper: the terminal picker; macOS (#618) has its own note and opens tabs in Terminal.</summary>
    public bool IsLinux => OperatingSystem.IsLinux();
    public bool IsMacOS => OperatingSystem.IsMacOS();
    /// <summary>The voice button and the Voice settings page; hidden on macOS until capture works there (#618).</summary>
    public bool VoiceSupported => PlatformSupport.Voice;
    public IReadOnlyList<string> LinuxTerminals => Launcher.LinuxTerminals;
    /// <summary>The window title and the bottom-left label name the running build, so any report says which version it was.</summary>
    public string AppTitle => "BoosterAI " + UpdateLogic.Current;
    public string VersionText => "v" + UpdateLogic.Current;
    /// <summary>The version link's accessible name (#226): "Visa ändringar i BoosterAI v0.48.0".</summary>
    public string VersionName => Loc.Format("version.name", VersionText);
    /// <summary>The status line at the bottom: neutral acknowledgements only; errors go to the banner (#153).</summary>
    public string Status { get => _status; private set => Set(ref _status, value); }
    /// <summary>The newest outcome is an error, shown in the error banner.</summary>
    public bool StatusIsError => Error.IsVisible;
    /// <summary>The danger banner at the top of the main window.</summary>
    public ErrorBannerViewModel Error { get; } = new();
    /// <summary>Low-quota warnings (#211), a quiet bar per agent/account/window in the banner area; never modal.</summary>
    public QuotaNotices Quota { get; } = new();

    // Every status publication invalidates pending recovery notices, even when its text is unchanged.
    internal long StatusRevision { get; private set; }
    private HashSet<TabViewModel>? _recoveredStatusRows;

    /// <summary>A neutral acknowledgement in the status line; it also retires an older error banner.</summary>
    public void ShowStatus(string text)
    {
        StatusRevision++;
        _recoveredStatusRows = null;
        _rowError = null;
        Status = text;
        Error.Hide();
    }

    /// <summary>
    /// An error in the banner, with the actions its kind offers (ErrorBannerViewModel.ActionsFor): pass
    /// <paramref name="retry"/> for kinds with Retry and <paramref name="tab"/> for kinds with Details.
    /// </summary>
    public void ShowError(ErrorKind kind, string text, Action? retry = null, TabViewModel? tab = null)
    {
        StatusRevision++;
        _recoveredStatusRows = null;
        Status = "";
        Error.Show(kind, text, retry, tab);
        _rowError = tab is not null && kind is ErrorKind.Restart or ErrorKind.RestartUnavailable or ErrorKind.Launch ? (tab, tab.CliStartAt) : null;
    }

    /// <summary>A start or restart error that belongs to a row (#365), with the row's cli-start when it was shown; null: none.</summary>
    private (TabViewModel Row, long? CliStart)? _rowError;

    /// <summary>
    /// The poll's step for a row's start or restart error (#365): once that row logs a new cli-start and runs, in place, after a
    /// retry or in a new tab, the error is over and the banner goes. Another row's error, and one shown after that cli-start, stay.
    /// </summary>
    internal void ClearRowError(TabViewModel row, TabState state, TabLog? log)
    {
        if (_rowError is not { } shown || shown.Row != row || !Error.IsVisible || Error.Tab != row) return;
        if (state != TabState.Running || log?.CliStartAt is not { } started || started == shown.CliStart) return;
        _rowError = null;
        Error.Hide();
    }

    /// <summary>A launch's outcome: "" clears the status, otherwise an invalid tab or a terminal that did not open.</summary>
    private void ShowLaunchOutcome(string error, IEnumerable<TabConfig> tabs, Action retry, string success = "")
    {
        if (error == "") { ShowStatus(success); return; }
        var enabled = TabGroups.Flatten(tabs.ToList()).Where(t => t.Enabled).ToList();
        if (enabled.Count == 0 || Launcher.Validate(enabled) != "") ShowError(ErrorKind.InvalidTab, error);
        else ShowError(ErrorKind.Launch, error, retry);
    }

    /// <summary>The window's own Start (with its after-launch policy); "Försök igen" after a failed start uses it.</summary>
    internal Action? LaunchFromWindow { get; set; }

    /// <summary>A startup notice only: a newer status or the first recovered tab's state change retires it.</summary>
    internal void ShowRecoveredStatus(IEnumerable<TabViewModel> rows, long expectedRevision)
    {
        if (StatusRevision != expectedRevision) return;
        var running = rows.Where(row => row.IsAlive).ToHashSet();
        if (running.Count == 0) return;
        ShowStatus(Loc.FormatCount("status.foundRunning", running.Count));
        _recoveredStatusRows = running;
    }

    internal void RecoveredTabChanged(TabViewModel row)
    {
        if (_recoveredStatusRows?.Contains(row) == true) DismissRecoveredStatus();
    }

    private void DismissRecoveredStatus()
    {
        if (_recoveredStatusRows is not null) ShowStatus("");
    }

    public string WslDistro
    {
        get => _cfg.WslDistro;
        set { if (_cfg.WslDistro == value.Trim()) return; _cfg.WslDistro = value.Trim(); ResetAccountLimitsForDistro(); SystemUpdate.DistroChanged(); InvalidateCompactMetadata(); Raise(); InitTask = InitAsync(checkSetup: true); }
    }

    /// <summary>Folder "Find projects" searches; empty = the default (Documents, else home).</summary>
    public string ProjectSearchRoot
    {
        get => _cfg.ProjectSearchRoot;
        set { value = (value ?? "").Trim(); if (_cfg.ProjectSearchRoot == value) return; _cfg.ProjectSearchRoot = value; Raise(); Raise(nameof(CanResetProjectSearchRoot)); }
    }
    public bool CanResetProjectSearchRoot => _cfg.ProjectSearchRoot != "";
    public string ProjectSearchRootDefault => ProjectScanner.DefaultRoot();
    public void ResetProjectSearchRoot() => ProjectSearchRoot = "";

    public string LinuxTerminal { get => _cfg.LinuxTerminal; set { _cfg.LinuxTerminal = value; Raise(); } }

    public IReadOnlyList<ColorTheme> Themes => Catalog.Themes;
    public ColorTheme Theme => Catalog.Theme(_cfg.ColorTheme);

    public ColorTheme SelectedTheme
    {
        get => Theme;
        set
        {
            if (value is null || value.Name == _cfg.ColorTheme) return;
            _cfg.ColorTheme = value.Name;
            Raise();
            foreach (var t in Tabs) t.RaiseColor();
        }
    }

    public bool HasTabs => Tabs.Count > 0;
    public int EnabledCount => Tabs.Count(t => t.Enabled);
    /// <summary>The chosen tabs Start opens: those not already running.</summary>
    public int ToStartCount => Tabs.Count(t => t.Enabled && !t.IsAlive);
    public bool CanLaunch => !IsClosingAll && !IsStarting && ToStartCount > 0;
    /// <summary>"Opens Cirrus, Delta": the tabs Start opens, so the button's count can be checked against the list.</summary>
    public string? LaunchTip => ToStartCount == 0 ? null
        : Loc.Format("launch.tip", string.Join(", ", Tabs.Where(t => t.WillStart).Select(t => t.Name)));
    internal void RaiseLaunchTip() => Raise(nameof(LaunchTip));
    public string LaunchLabel => IsStarting ? Loc.Get("launch.starting") : ToStartCount switch
    {
        0 when EnabledCount > 0 => Loc.Get("launch.allRunning"),
        0 => Loc.Get("launch.none"),
        var n => Loc.FormatCount("launch", n),
    };

    /// <summary>Language setting shown in Settings; the change applies after a restart.</summary>
    public IReadOnlyList<LanguageChoice> LanguageChoices { get; } =
        [new(Loc.Auto), new("sv"), new("en")];

    /// <summary>"After Start" setting: keep the window open, minimize it, or close it.</summary>
    public IReadOnlyList<AfterLaunchChoice> AfterLaunchChoices { get; } = [.. AfterLaunchPolicy.All.Select(m => new AfterLaunchChoice(m))];
    public string AfterLaunch => AfterLaunchPolicy.Normalize(_cfg.AfterLaunch);

    public AfterLaunchChoice SelectedAfterLaunch
    {
        get => AfterLaunchChoices.First(c => c.Id == AfterLaunch);
        set
        {
            if (value is null || value.Id == AfterLaunch) return;
            _cfg.AfterLaunch = value.Id;
            Raise();
        }
    }
    /// <summary>The context handover setting (#375): ask, always or never.</summary>
    public IReadOnlyList<HandoffChoice> HandoffChoices { get; } = [.. Handoff.Modes.Select(m => new HandoffChoice(m))];
    public string ContextHandoff => Handoff.Normalize(_cfg.ContextHandoff);

    public HandoffChoice SelectedHandoff
    {
        get => HandoffChoices.First(c => c.Id == ContextHandoff);
        set
        {
            if (value is null || value.Id == ContextHandoff) return;
            _cfg.ContextHandoff = value.Id;
            Raise();
        }
    }
    /// <summary>The close button setting (#657): exit, minimize to the taskbar or hide in the tray (offered on Windows only).</summary>
    public IReadOnlyList<CloseButtonChoice> CloseButtonChoices { get; } =
        [.. CloseButtonPolicy.Offered(CloseButtonPolicy.TrayPlatform).Select(m => new CloseButtonChoice(m))];
    /// <summary>The chosen mode or the platform default; the window falls back from the tray to Minimize itself when no tray icon can be shown.</summary>
    public string CloseButton => CloseButtonPolicy.Resolve(_cfg.CloseButton, CloseButtonPolicy.TrayPlatform);

    /// <summary>The picker shows the mode in effect: a tray choice carried over to a platform without a tray shows as Minimize.</summary>
    public CloseButtonChoice SelectedCloseButton
    {
        get
        {
            var id = CloseButtonPolicy.Effective(_cfg.CloseButton, CloseButtonPolicy.TrayPlatform);
            return CloseButtonChoices.FirstOrDefault(c => c.Id == id) ?? new CloseButtonChoice(id);
        }
        set
        {
            if (value is null || value.Id == CloseButton || CloseButtonPolicy.Normalize(value.Id).Length == 0) return;
            _cfg.CloseButton = value.Id;
            Raise();
        }
    }

    /// <summary>
    /// The window hid in the tray icon (#657): the first time ever, a notification says where BoosterAI went and how to get it
    /// back or quit. Remembered in the config, so it is shown once, whatever the Notifications setting. After Start's Close hides
    /// the window whatever the close button setting (#677), so that path explains After Start rather than advising a close
    /// button choice that does not apply to it.
    /// </summary>
    internal void NoteHiddenInTray(bool afterStart = false)
    {
        if (_cfg.TrayNoticeShown) return;
        _cfg.TrayNoticeShown = true;
        Save();
        ShowNotification(Loc.Get("notify.tray.title"), Loc.Get(afterStart ? "notify.tray.body.afterStart" : "notify.tray.body"), false);
    }
    public bool Notifications { get => _cfg.Notifications; set { _cfg.Notifications = value; Raise(); } }
    /// <summary>Notify when an agent's permission prompt waits for approval (#295); only with <see cref="Notifications"/> on.</summary>
    public bool ApprovalNotifications { get => _cfg.ApprovalNotifications; set { _cfg.ApprovalNotifications = value; Raise(); } }
    /// <summary>Notify when a tab goes from working to idle with nothing left to do (#620); only with <see cref="Notifications"/> on.</summary>
    public bool IdleNotifications { get => _cfg.IdleNotifications; set { _cfg.IdleNotifications = value; Raise(); } }
    public bool SoundEffects { get => _cfg.SoundEffects; set { _cfg.SoundEffects = value; Raise(); } }
    /// <summary>Settings → General (#564): a sound when an agent asks a question; only with <see cref="SoundEffects"/> on.</summary>
    public bool QuestionSound { get => _cfg.QuestionSound; set { _cfg.QuestionSound = value; Raise(); } }
    /// <summary>Settings → General (#564): the volume of all sound effects, 0-100 percent.</summary>
    public double SoundVolume
    {
        get => SoundCatalog.ClampVolume(_cfg.SoundVolume);
        set { _cfg.SoundVolume = SoundCatalog.ClampVolume((int)Math.Round(value)); Raise(); }
    }

    /// <summary>The short sound after the volume slider is released (#564); silent while sound effects are off.</summary>
    internal void PlayVolumeSample()
    {
        if (_cfg.SoundEffects) Sound.Play(SoundEffect.Finished, SoundCatalog.ClampVolume(_cfg.SoundVolume));
    }

    /// <summary>Plays the sound effects (#240); silent by default so tests never make a sound, the app sets the real one at startup.</summary>
    internal ISoundPlayer Sound { get; set; } = new NoSoundPlayer();
    internal Func<DateTime> SoundClock { get; set; } = () => DateTime.UtcNow;
    private readonly Dictionary<SoundEffect, DateTime> _soundPlayed = [];

    /// <summary>Plays an effect when Sound effects is on and the same effect has not played in the last few seconds. May run off the UI thread.</summary>
    internal void PlaySound(SoundEffect effect)
    {
        if (!_cfg.SoundEffects || effect == SoundEffect.Question && !_cfg.QuestionSound) return;
        var now = SoundClock();
        lock (_soundPlayed)
        {
            if (_soundPlayed.TryGetValue(effect, out var last) && now - last < SoundCatalog.Throttle) return;
            _soundPlayed[effect] = now;
        }
        Sound.Play(effect, SoundCatalog.ClampVolume(_cfg.SoundVolume));
    }
    /// <summary>Settings → General (#211): warn in the main window when a plan window has little quota left.</summary>
    public bool QuotaWarn { get => _cfg.QuotaWarn; set { _cfg.QuotaWarn = value; Raise(); } }
    /// <summary>The warning threshold as a used share (#369); a config from before reads its old remaining threshold as 100 − x.</summary>
    public decimal? QuotaWarnUsedPercent
    {
        get => _cfg.QuotaWarnUsed();
        set { if (value is { } v) _cfg.QuotaWarnUsedPercent = QuotaWarnings.NormalizeUsed((int)Math.Round(v)); Raise(); }
    }
    /// <summary>Settings → General (#275): ask running agents to save their state when an account's quota is nearly used up.</summary>
    public bool QuotaSaveNotice { get => _cfg.QuotaSaveNotice; set { _cfg.QuotaSaveNotice = value; Raise(); } }
    public decimal? QuotaSaveNoticeUsedPercent
    {
        get => _cfg.QuotaSaveNoticeUsed();
        set { if (value is { } v) _cfg.QuotaSaveNoticeUsedPercent = QuotaWarnings.NormalizeUsed((int)Math.Round(v)); Raise(); }
    }
    public bool AutoUpdateClis { get => _cfg.AutoUpdateClis; set { _cfg.AutoUpdateClis = value; Raise(); } }
    public bool ShowTabLogo { get => _cfg.ShowTabLogo; set { _cfg.ShowTabLogo = value; Raise(); } }
    /// <summary>Settings → Appearance (#431): the start page's model gauges under the tab list.</summary>
    /// <summary>The keyboard shortcut hints (AppConfig.ShowShortcutHints, #533, #537).</summary>
    public bool ShowShortcutHints { get => _cfg.ShowShortcutHints; set { _cfg.ShowShortcutHints = value; Raise(); } }
    public bool ShowModelGauges { get => _cfg.ShowModelGauges; set { _cfg.ShowModelGauges = value; Raise(); Raise(nameof(HasModelGauges)); } }
    public bool TabStatusChannel { get => _cfg.TabStatusChannel; set { _cfg.TabStatusChannel = value; Raise(); RaiseChannels(); UpdateTabPeers(); } }
    public bool AutoClearIdle { get => _cfg.AutoClearIdle; set { _cfg.AutoClearIdle = value; Raise(); RefreshContextMode(); } }
    /// <summary>The auto-clear minutes for the number box (decimal? is what it binds); an empty box keeps the last value.</summary>
    public decimal? AutoClearMinutes
    {
        get => AutoClear.Minutes(_cfg.AutoClearMinutes);
        set { if (value is { } v) { _cfg.AutoClearMinutes = AutoClear.Minutes((int)Math.Round(v)); } Raise(); }
    }

    /// <summary>The update prompt in the main window.</summary>
    public UpdateViewModel Update { get; }

    /// <summary>The offer to allow the commands agy denied in Run once tabs.</summary>
    public DenialViewModel Denial { get; }

    /// <summary>The WSL memory optimization and hardware recommendations (#76).</summary>
    public OptimizationViewModel Optimization { get; }

    public bool CheckForUpdates
    {
        get => _cfg.CheckForUpdates;
        set
        {
            if (_cfg.CheckForUpdates == value) return;
            _cfg.CheckForUpdates = value;
            Raise();
            Update.SettingChanged();
        }
    }

    public string CheckForUpdatesTip => Loc.Format("settings.updates.tip", UpdateLogic.Current);

    public LanguageChoice SelectedLanguage
    {
        get => LanguageChoices.FirstOrDefault(c => c.Id == _cfg.Language) ?? LanguageChoices[0];
        set
        {
            if (value is null || value.Id == _cfg.Language) return;
            _cfg.Language = value.Id;
            Raise();
        }
    }

    /// <summary>Appearance setting shown in Settings; applies to all open windows at once.</summary>
    public IReadOnlyList<ThemeChoice> AppearanceChoices { get; } = [new("auto"), new("light"), new("dark")];

    public ThemeChoice SelectedAppearance
    {
        get => AppearanceChoices.FirstOrDefault(c => c.Id == _cfg.AppTheme) ?? AppearanceChoices[0];
        set
        {
            if (value is null || value.Id == _cfg.AppTheme) return;
            _cfg.AppTheme = value.Id;
            (Avalonia.Application.Current as App)?.ApplyTheme();
            Raise();
        }
    }

    /// <summary>Global CLI zoom shown in Settings: saved at once (a killed app or a second instance must not lose it,
    /// #61); Windows Terminal applies it to open BoosterAI tabs too, other terminals on the next start.</summary>
    public IReadOnlyList<ZoomChoice> ZoomChoices { get; } = [.. Launcher.ZoomChoices.Select(p => new ZoomChoice(p))];

    public ZoomChoice SelectedZoom
    {
        get => ZoomChoices.FirstOrDefault(c => c.Percent == _cfg.ZoomPercent) ?? ZoomChoices[0];
        set
        {
            if (value is null || value.Percent == _cfg.ZoomPercent) return;
            _cfg.ZoomPercent = value.Percent;
            Raise();
            Save();
            Launcher.ApplyZoom(value.Percent);
        }
    }

    /// <summary>The main window's own zoom (#298), one of <see cref="MainZoom.Steps"/>; a stray saved value reads as its nearest step.</summary>
    public int MainZoomPercent
    {
        get => MainZoom.Normalize(_cfg.MainZoomPercent);
        set
        {
            var percent = MainZoom.Normalize(value);
            if (percent == _cfg.MainZoomPercent) return;
            _cfg.MainZoomPercent = percent;
            RaiseMainZoom();
            // Saved at once, as the CLI zoom is (#61): a killed app or a second instance must not lose it.
            Save();
        }
    }

    /// <summary>
    /// The automatic factor for the screen the main window is on (#301), set by the window from <see cref="ScreenDensity"/>:
    /// below 1 on a screen sparser than the densest connected one, otherwise 1. Not saved; the window recomputes it.
    /// </summary>
    public double ScreenZoomFactor
    {
        get => _screenZoomFactor;
        set
        {
            var factor = value is > 0 and < 1 ? value : 1;
            if (factor == _screenZoomFactor) return;
            _screenZoomFactor = factor;
            RaiseMainZoom();
        }
    }
    private double _screenZoomFactor = 1;

    /// <summary>The Appearance setting (#301): adjust the window zoom to the screen. Saved at once, as the window zoom is.</summary>
    public bool MainZoomAuto
    {
        get => _cfg.MainZoomAuto;
        set
        {
            if (value == _cfg.MainZoomAuto) return;
            _cfg.MainZoomAuto = value;
            Raise();
            RaiseMainZoom();
            Save();
        }
    }

    /// <summary>The automatic factor in effect: the screen's, or 1 with the setting off (then everything is as in #298).</summary>
    public double MainZoomAutoFactor => _cfg.MainZoomAuto ? _screenZoomFactor : 1;
    public bool IsMainZoomAdjusted => MainZoomAutoFactor < 1;

    /// <summary>The level the window shows: <see cref="MainZoomPercent"/> (the user's own, the saved one) times the automatic factor.</summary>
    public int MainZoomEffectivePercent => MainZoom.Effective(MainZoomPercent, MainZoomAutoFactor);
    public double MainZoomScale => MainZoomEffectivePercent / 100.0;
    public string MainZoomText => Loc.Format("zoom.percent", MainZoomEffectivePercent);
    public string MainZoomResetName => IsMainZoomAdjusted
        ? Loc.Format("windowZoom.reset.autoName", MainZoomText)
        : Loc.Format("windowZoom.reset.name", MainZoomText);
    public string MainZoomResetTip => IsMainZoomAdjusted
        ? Loc.Format("windowZoom.reset.autoTip", Loc.Format("zoom.percent", (int)Math.Round(MainZoomAutoFactor * 100, MidpointRounding.AwayFromZero)),
            Loc.Format("zoom.percent", MainZoomPercent))
        : Loc.Get("windowZoom.reset.tip");
    public bool CanZoomIn => MainZoomPercent < MainZoom.Max;
    /// <summary>Only while a smaller step would show smaller: with the automatic factor the lowest steps all land on the 50 % limit.</summary>
    public bool CanZoomOut => MainZoomPercent > MainZoom.Min && MainZoom.Effective(MainZoom.Out(MainZoomPercent), MainZoomAutoFactor) < MainZoomEffectivePercent;

    public void ZoomIn() => MainZoomPercent = MainZoom.In(MainZoomPercent);
    public void ZoomOut() { if (CanZoomOut) MainZoomPercent = MainZoom.Out(MainZoomPercent); }
    public void ResetZoom() => MainZoomPercent = MainZoom.Default;

    /// <summary>Applies a Ctrl+Plus/Minus/0 key; true when the key was a zoom key (even at a limit, where nothing changes).</summary>
    public bool Zoom(ZoomKey key)
    {
        switch (key)
        {
            case ZoomKey.In: ZoomIn(); return true;
            case ZoomKey.Out: ZoomOut(); return true;
            case ZoomKey.Reset: ResetZoom(); return true;
            default: return false;
        }
    }

    /// <summary>
    /// The app-wide window zoom (#304) that every window follows: this view model's saved level and automatic setting, kept in
    /// step by <see cref="RaiseMainZoom"/>; a zoom key in any window comes back to <see cref="Zoom"/>, so the level is saved here.
    /// </summary>
    public WindowZoomState WindowZoom => _windowZoom ??= new WindowZoomState(Zoom, MainZoomPercent, MainZoomAuto);
    private WindowZoomState? _windowZoom;

    private void RaiseMainZoom()
    {
        _windowZoom?.Update(MainZoomPercent, MainZoomAuto);
        foreach (var name in new[] { nameof(MainZoomPercent), nameof(MainZoomAutoFactor), nameof(IsMainZoomAdjusted), nameof(MainZoomEffectivePercent),
            nameof(MainZoomScale), nameof(MainZoomText), nameof(MainZoomResetName), nameof(MainZoomResetTip), nameof(CanZoomIn), nameof(CanZoomOut) })
            Raise(name);
    }

    /// <summary>
    /// The start command column (and its header) shows only while a visible row can use or install the orchestra (#152)
    /// or has a command to choose (#255);
    /// otherwise its width is 0 and the status column gets the room.
    /// </summary>
    public bool ShowOrchestraColumn => _showOrchestraColumn;
    private bool _showOrchestraColumn;

    internal void OrchestraColumnChanged()
    {
        var show = _visibleTabs.Any(t => t.CanOrkester || t.CanInstallOrkester || t.ShowStartCommands);
        if (show == _showOrchestraColumn) return;
        _showOrchestraColumn = show;
        Raise(nameof(ShowOrchestraColumn));
    }

    /// <summary>
    /// The rows the list shows (#345). With <see cref="HideUnchecked"/> on, a row whose checkbox is unticked is hidden, a subtab
    /// by its own box; a running (or starting) tab stays visible whatever its box says. A project row stays while any of its
    /// subtabs is shown, so the group card keeps its own top edge and the subtab its project (#346).
    /// </summary>
    private TabViewModel[] ShownTabs()
    {
        if (!HideUnchecked) return Tabs.ToArray();
        static bool Own(TabViewModel t) => t.Enabled || t.IsAlive;
        return Tabs.Where(t => Own(t) || (t.IsProject && Tabs.Any(s => s.Parent == t && Own(s)))).ToArray();
    }

    /// <summary>The "Hide unchecked" toggle in the top bar (#345). Saved at once, like the window zoom.</summary>
    public bool HideUnchecked
    {
        get => _cfg.HideUnchecked;
        set
        {
            if (value == _cfg.HideUnchecked) return;
            _cfg.HideUnchecked = value;
            Raise();
            TabsChanged();
            Save();
        }
    }

    /// <summary>The user's preferred layout in the embedded terminal view (#399). Saved at once, like <see cref="HideUnchecked"/>.</summary>
    public string TerminalLayout
    {
        get => BoosterAI.TerminalLayout.Normalize(_cfg.TerminalLayout);
        set
        {
            var normalized = BoosterAI.TerminalLayout.Normalize(value);
            if (normalized == _cfg.TerminalLayout) return;
            _cfg.TerminalLayout = normalized;
            _cfg.TerminalPaneSizes = null;
            Raise();
            Save();
        }
    }

    /// <summary>For screenshots (--fake-terminal-layout): sets the preferred layout in memory without writing config.json.</summary>
    internal void SetSampleTerminalLayout(string layoutId)
    {
        _cfg.TerminalLayout = BoosterAI.TerminalLayout.Normalize(layoutId);
        Raise(nameof(TerminalLayout));
    }

    /// <summary>Remembered tab IDs per pane slot in multi-pane terminal layouts (#409).</summary>
    public IReadOnlyList<string> TerminalPaneTabs => _cfg.TerminalPaneTabs;

    internal TerminalPaneSizes? PaneSizes => _cfg.TerminalPaneSizes;

    internal void SavePaneSizes(TerminalPaneSizes sizes)
    {
        // A temporary layout after a resize must never overwrite the chosen layout's proportions.
        if (sizes.LayoutId != TerminalLayout) return;
        _cfg.TerminalPaneSizes = sizes;
        Save();
    }

    /// <summary>#746: the Issueflow view's remembered zoom, page and maximized pane, saved in config.json.</summary>
    internal IssueflowViewState IssueflowView => _issueflowView ??= new IssueflowViewState(_cfg, Save);
    private IssueflowViewState? _issueflowView;

    /// <summary>Updates the remembered pane tab IDs and saves config.json immediately when they changed (#409).</summary>
    internal void SetTerminalPaneTabs(IReadOnlyList<string> ids)
    {
        var normalized = BoosterAI.TerminalLayout.NormalizePaneTabs(ids);
        if (_cfg.TerminalPaneTabs.SequenceEqual(normalized, StringComparer.Ordinal)) return;
        _cfg.TerminalPaneTabs = normalized;
        Raise(nameof(TerminalPaneTabs));
        Save();
    }

    /// <summary>Hides and shows BoosterAI's Windows Terminal windows (#368); tests replace its window handling.</summary>
    internal TerminalHider TerminalHider { get; } = new();

    /// <summary>Whether the setting "Show the WSL window behind BoosterAI" is offered (Windows; on Linux "Open the tabs in a terminal window", #566).</summary>
    public static bool ShowWslSupported => TerminalHider.Supported;

    /// <summary>The setting's text: on Linux there is no WSL window, the setting chooses whether tabs open a terminal window (#566),
    /// on macOS (#635) whether they open in Terminal windows.</summary>
    public string ShowWslText => Loc.Get(ShowWslKey);

    /// <summary>The setting's explanation, see <see cref="ShowWslText"/>.</summary>
    public string ShowWslTip => Loc.Get(ShowWslKey + ".tip");

    private string ShowWslKey => Optimization.IsWindows ? "settings.showWsl" : Optimization.IsMacOS ? "settings.showWsl.mac" : "settings.showWsl.linux";

    /// <summary>
    /// The setting "Show the WSL window behind BoosterAI" (#393), off by default and applied and saved at once: on shows
    /// BoosterAI's Windows Terminal windows, off hides them again. It replaced the main window's "Hide WSL" toggle (#368).
    /// </summary>
    public bool ShowWsl
    {
        get => _cfg.ShowWsl;
        set
        {
            if (value == _cfg.ShowWsl) return;
            _cfg.ShowWsl = value;
            Raise();
            Raise(nameof(TerminalsHidden));
            ApplyTerminalHide();
            Save();
        }
    }

    /// <summary>
    /// Whether the terminal windows are kept hidden: the opposite of <see cref="ShowWsl"/>, true by default (#393). While it is, a
    /// row click goes to <see cref="OpenEmbeddedTerminal"/> instead of showing Windows Terminal. Setting it false (the terminal
    /// view's "Open in Windows Terminal") turns the setting on.
    /// </summary>
    public bool TerminalsHidden
    {
        get => !_cfg.ShowWsl;
        set => ShowWsl = !value;
    }

    private string[] TerminalWindowNames() =>
        Tabs.Select(t => t.Session?.WindowName).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Applies <see cref="TerminalsHidden"/> to the windows now, off the UI thread (a window can be slow to answer).</summary>
    internal Task ApplyTerminalHide()
    {
        var on = !_cfg.ShowWsl;
        var names = TerminalWindowNames();
        return HideTask = HideTask.ContinueWith(_ => TerminalHider.Set(on, names), TaskScheduler.Default);
    }

    /// <summary>
    /// While <see cref="TerminalsHidden"/> is on, hides the session windows at once and watches them closely for a while (#384):
    /// rejoined at start-up, opened or brought forward by a start or an arrange; the status poll alone hides them seconds later.
    /// </summary>
    private void KeepTerminalsHidden() => TerminalHider.Watch(TerminalWindowNames());

    /// <summary>The latest <see cref="ApplyTerminalHide"/>; tests wait for it.</summary>
    internal Task HideTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The seam for the embedded terminal view (#367): called for a row click while <see cref="TerminalsHidden"/> is on, where
    /// Windows Terminal must stay hidden. Does nothing visible yet; the view subscribes here.
    /// </summary>
    public void OpenEmbeddedTerminal(TabViewModel tab) => EmbeddedTerminalRequested?.Invoke(tab);

    /// <summary>Raised by <see cref="OpenEmbeddedTerminal"/> (#367 shows the tab's terminal view on it).</summary>
    public event Action<TabViewModel>? EmbeddedTerminalRequested;

    /// <summary>
    /// What one row gives the list-wide refresh (#498): the order and group card, Start, Close all, Restart all and the restart
    /// buttons read nothing else that a status poll can change.
    /// </summary>
    private readonly record struct TabInputs(TabViewModel Row, TabViewModel? Parent, TabState? State, TabTrack? Track, TabConfig? LaunchedAs,
        bool Enabled, bool PendingRestart, bool Restarting, bool RestartQueued, bool IsClosing, bool WindowClosed);

    private (TabInputs[] Rows, bool ClosingAll, bool Starting, bool HideUnchecked) _tabsChangedFrom = ([], false, false, false);

    private (TabInputs[] Rows, bool ClosingAll, bool Starting, bool HideUnchecked) TabsChangedInputs() =>
        ([.. Tabs.Select(t => new TabInputs(t, t.Parent, t.CurrentState, t.Track, t.LaunchedAs, t.Enabled, t.PendingRestart, t.Restarting,
            t.RestartQueued, t.IsClosing, t.WindowClosed))], IsClosingAll, IsStarting, HideUnchecked);

    /// <summary>
    /// The status poll's refresh (#498): <see cref="TabsChanged"/> only when a row's state, track, launch, restart or close changed since
    /// the last one, from the poll or anywhere else; an idle poll raises nothing. The gauges follow the clock (#431), so they always rebuild.
    /// </summary>
    internal void TabsChangedIfNeeded()
    {
        var now = TabsChangedInputs();
        if (now.ClosingAll == _tabsChangedFrom.ClosingAll && now.Starting == _tabsChangedFrom.Starting
            && now.HideUnchecked == _tabsChangedFrom.HideUnchecked && now.Rows.AsSpan().SequenceEqual(_tabsChangedFrom.Rows))
            ModelGaugesChanged();
        else
            TabsChanged();
    }

    public void TabsChanged()
    {
        _tabsChangedFrom = TabsChangedInputs();
        // #779: an open newer-model offer follows tabs that start, stop or got another model meanwhile.
        if (ModelUpgrade.IsVisible) CheckModelUpgrades();
        // Status polling must not replace ItemsSource and destroy an open row editor or popup.
        var projects = Tabs.Where(t => t.IsProject).ToArray();
        if (!_projects.SequenceEqual(projects))
        {
            _projects = projects;
            Raise(nameof(Projects));
        }
        var visible = ShownTabs();
        if (!_visibleTabs.SequenceEqual(visible))
        {
            _visibleTabs = visible;
            Raise(nameof(VisibleTabs));
        }
        foreach (var project in Projects) project.GroupChanged();
        foreach (var tab in Tabs) tab.OrderChanged();
        OrchestraColumnChanged();
        RefreshConversationChoices();
        Raise(nameof(HasTabs));
        ModelGaugesChanged();
        Raise(nameof(EnabledCount));
        Raise(nameof(ToStartCount));
        Raise(nameof(CanLaunch));
        Raise(nameof(LaunchLabel));
        Raise(nameof(LaunchTip));
        Raise(nameof(CanCloseAll));
        Raise(nameof(CloseAllTip));
        RestartableChanged();
        SetupRowsChanged();
    }

    /// <summary>CLI --continue/--last selects by folder, so a group with matching CLIs must never resume a sibling's conversation.</summary>
    internal bool SharesConversationDirectory(TabViewModel row, string llm)
    {
        var project = row.Parent ?? row;
        return Tabs.Any(other => other != row && (other.Parent ?? other) == project
            && (other.Llm == llm || other.LaunchedAs?.Llm == llm));
    }

    internal void RefreshConversationChoices()
    {
        foreach (var tab in Tabs) tab.RaiseRestartTip();
    }

    internal void RestartableChanged()
    {
        Raise(nameof(RestartableCount));
        Raise(nameof(CanRestartAll));
        Raise(nameof(RestartAllLabel));
    }

    /// <summary>Moves a whole project group, or a child within its own group; runtime rows keep their identity.</summary>
    public void MoveTab(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= Tabs.Count || newIndex < 0 || newIndex >= Tabs.Count || oldIndex == newIndex) return;
        var source = Tabs[oldIndex];
        var target = Tabs[newIndex];
        if (source.Parent is { } parent)
        {
            if (target.Parent != parent) return;
            Tabs.Move(oldIndex, newIndex);
        }
        else
        {
            var targetProject = target.Parent ?? target;
            if (source == targetProject) return;
            var projects = Projects.ToList();
            var group = Tabs.Where(t => t == source || t.Parent == source).ToList();
            var projectIndex = projects.IndexOf(targetProject);
            projects.Remove(source);
            projects.Insert(projectIndex, source);
            var order = projects.SelectMany(p => p == source ? group : Tabs.Where(t => t == p || t.Parent == p).ToList()).ToList();
            for (var i = 0; i < order.Count; i++) Tabs.Move(Tabs.IndexOf(order[i]), i);
        }
        Save();
        ScheduleArrange(reorder: true);
    }

    /// <summary>
    /// The row a keyboard move (Alt+Up/Down, the row menu) swaps with (#156): the neighbouring project for a project,
    /// the neighbouring subtab within the same project for a subtab; null at either end.
    /// </summary>
    internal TabViewModel? StepTarget(TabViewModel tab, int delta)
    {
        if (!Tabs.Contains(tab) || delta == 0) return null;
        var peers = tab.Parent is { } parent ? Tabs.Where(t => t.Parent == parent).ToList() : Projects.ToList();
        var index = peers.IndexOf(tab) + Math.Sign(delta);
        return index >= 0 && index < peers.Count ? peers[index] : null;
    }

    public bool CanMoveStep(TabViewModel tab, int delta) => StepTarget(tab, delta) is not null;

    /// <summary>Moves a row one step up (-1) or down (+1) among its peers, a project with its subtabs, and saves the order.</summary>
    public bool MoveStep(TabViewModel tab, int delta)
    {
        if (StepTarget(tab, delta) is not { } target) return false;
        MoveTabRelative(tab, target, after: delta > 0);
        return true;
    }

    /// <summary>A drop belongs before/after an entire project, even when its main row is followed by children.</summary>
    public void MoveTabRelative(TabViewModel source, TabViewModel target, bool after)
    {
        if (!Tabs.Contains(source) || !Tabs.Contains(target) || source == target) return;
        if (source.Parent is { } parent)
        {
            if (target.Parent != parent) return;
            var siblings = Tabs.Where(t => t.Parent == parent).ToList();
            siblings.Remove(source);
            var index = siblings.IndexOf(target) + (after ? 1 : 0);
            MoveTab(Tabs.IndexOf(source), Tabs.IndexOf(parent) + 1 + index);
        }
        else
        {
            var targetProject = target.Parent ?? target;
            if (targetProject == source) return;
            var projects = Projects.ToList();
            projects.Remove(source);
            projects.Insert(projects.IndexOf(targetProject) + (after ? 1 : 0), source);
            var order = projects.SelectMany(p => Tabs.Where(t => t == p || t.Parent == p).ToList()).ToList();
            for (var i = 0; i < order.Count; i++) Tabs.Move(Tabs.IndexOf(order[i]), i);
            Save();
            ScheduleArrange(reorder: true);
        }
    }

    /// <summary>
    /// Why <paramref name="name"/> cannot be <paramref name="tab"/>'s name (#258), or "": empty, containing ';' (the launch
    /// validation) or taken, ignoring case and surrounding spaces, by another project (for a project) or another subtab of the
    /// same project (for a subtab).
    /// </summary>
    internal string RenameProblem(TabViewModel tab, string name)
    {
        var trimmed = name.Trim();
        if (trimmed == "") return Loc.Get("rename.err.empty");
        if (trimmed.Contains(';')) return Loc.Format("err.name", trimmed);
        if (Tabs.Any(t => t != tab && t.Parent == tab.Parent && string.Equals(t.Name.Trim(), trimmed, StringComparison.CurrentCultureIgnoreCase)))
            return Loc.Format(tab.IsSubTab ? "rename.err.duplicate.subtab" : "rename.err.duplicate", trimmed);
        return "";
    }

    internal void ApplyRename(TabViewModel tab, string old, string name)
    {
        tab.Name = name;
        Save();
        // A closed tab gets the new name at its next start. An open tab takes it at the next status poll (#281): the poll rewrites
        // its title file and sends the new name to its PTY. TerminalOrder finds it by the launch name or the new one.
        ShowStatus(Loc.Format(tab.IsSubTab ? "rename.done.subtab" : "rename.done", old.Trim(), name));
    }

    public TabViewModel AddSubTab(TabViewModel project)
    {
        project = project.Parent ?? project;
        if (!Tabs.Contains(project)) throw new ArgumentException("Project is not configured.", nameof(project));
        var siblings = Tabs.Where(t => t.Parent == project).ToList();
        var number = 2;
        string name;
        do { name = project.Name.Trim() + " · " + number++; } while (Tabs.Any(t => t.Name == name));
        var config = project.ToConfig(forLaunch: false);
        config.Id = Guid.NewGuid().ToString("N");
        config.Name = name;
        config.Expanded = false;
        var child = new TabViewModel(config, this, Tabs.Count) { Parent = project };
        Tabs.Insert(Tabs.IndexOf(project) + siblings.Count + 1, child);
        project.Expanded = true;
        CheckOrkester(child);
        Save();
        return child;
    }

    /// <summary>Running/idle-shell tabs must be closed before removing their monitoring/configuration.</summary>
    public bool RemoveSubTab(TabViewModel tab)
    {
        if (!tab.CanRemoveSubTab || !Tabs.Contains(tab)) return false;
        Tabs.Remove(tab);
        Save();
        return true;
    }

    /// <summary>A new project's colour: the palette's next after the last project's (#152).</summary>
    private int NextProjectColor() => Catalog.NextColorIndex(Tabs.LastOrDefault(t => t.IsProject)?.ColorIndex);

    public void AddTab()
    {
        var tab = new TabViewModel(new TabConfig { Id = Guid.NewGuid().ToString("N"), ColorIndex = NextProjectColor() }, this, Tabs.Count);
        Tabs.Add(tab);
        CheckOrkester(tab);
    }

    /// <summary>Local paths of the projects already added, for leaving them out of "Hitta projekt".</summary>
    public IEnumerable<string> ProjectPaths =>
        Tabs.Select(t => PathMapping.ToLocalPath(t.Directory, _cfg.WslDistro, _wslHome)).OfType<string>();

    /// <summary>Adds the folders picked in "Hitta projekt" as tabs named after their folder.</summary>
    public void Import(IReadOnlyList<FoundProject> projects)
    {
        // The blank row Settings adds for a first project is replaced, not kept next to the imports.
        if (Tabs is [{ } only] && only.Directory.Trim() is "" or "~" && Loc.IsDefaultTabName(only.Name)) Tabs.Clear();
        foreach (var p in projects)
        {
            var tab = new TabViewModel(new TabConfig { Id = Guid.NewGuid().ToString("N"), Name = p.Name, Directory = PathMapping.ToTabPath(p.Path), ColorIndex = NextProjectColor() }, this, Tabs.Count);
            Tabs.Add(tab);
            CheckOrkester(tab);
        }
        if (projects.Count > 0) ShowStatus(Loc.FormatCount("status.imported", projects.Count));
    }

    /// <summary>The latest <see cref="InitAsync"/>; tests wait for it so its lifecycle check cannot land in theirs.</summary>
    internal Task InitTask { get; private set; } = Task.CompletedTask;

    /// <summary>Resolves the WSL home (for ~ paths on Windows), then checks every tab (and the setup when the distribution changed).</summary>
    private async Task InitAsync(bool checkSetup)
    {
        if (OperatingSystem.IsWindows()) _wslHome = await Task.Run(() => QueryWslHome(_cfg.WslDistro));
        foreach (var t in Tabs) CheckOrkester(t);
        // The detector needs only the distribution, not the home, so startup need not wait for it (#494).
        if (checkSetup) CheckSetup();
    }

    private readonly HashSet<string> _orkesterInFlight = [];
    private readonly bool _checkOrkester;

    /// <summary>Number of directory checks currently running (UI thread only).</summary>
    public int OrkesterChecksInFlight => _orkesterInFlight.Count;

    /// <summary>Re-checks every tab, so an orchestra installed or removed outside the app shows up (#189). Directories already being checked are skipped.</summary>
    public void RefreshOrkester()
    {
        foreach (var t in Tabs.ToArray()) CheckOrkester(t);
    }

    public void CheckOrkester(TabViewModel tab)
    {
        if (!_checkOrkester) return;
        var local = PathMapping.ToLocalPath(tab.Directory, _cfg.WslDistro, _wslHome);
        if (local is null) { tab.HasOrkester = null; return; }
        // One check per directory at a time: tabs sharing a directory pick up the result of the first request.
        if (!_orkesterInFlight.Add(local)) return;
        Task.Run(() =>
        {
            bool? has;
            try { has = System.IO.Directory.Exists(local) ? PathMapping.HasOrkester(local) : null; }
            catch (Exception) { has = null; }
            Dispatcher.UIThread.Post(() =>
            {
                _orkesterInFlight.Remove(local);
                // Ignore a result for a directory the user has typed away from.
                foreach (var t in Tabs.ToArray())
                    if (PathMapping.ToLocalPath(t.Directory, _cfg.WslDistro, _wslHome) == local) t.HasOrkester = has;
            });
        });
    }

    private static string? QueryWslHome(string distro)
    {
        try
        {
            var psi = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-d", distro, "--exec", "printenv", "HOME" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var home = p.StandardOutput.ReadToEnd().Trim();
            return p.WaitForExit(5000) && home.StartsWith('/') ? home : null;
        }
        catch (Exception) { return null; }
    }

    private AppConfig Snapshot(bool forLaunch)
    {
        _cfg.Tabs = forLaunch ? Tabs.Select(t => t.ToConfig(true)).ToList() : Projects.Select(project =>
        {
            var config = project.ToConfig(false);
            config.SubTabs = Tabs.Where(t => t.Parent == project).Select(t =>
            {
                var child = t.ToConfig(false);
                child.Directory = ""; // The folder is configured once on the project.
                return child;
            }).ToList();
            return config;
        }).ToList();
        return _cfg;
    }

    public void Save()
    {
        using var uiActivity = UiActivity.Enter("config-save");
        try
        {
            var monitorWasOn = _cfg.AssistantMonitor;
            if (ConfigStore.TryRead() is { } disk && ConfigMerge.TakeOthers(_cfg, _saved, disk)) SettingsTakenOver(monitorWasOn);
            var cfg = Snapshot(forLaunch: false);
            ConfigStore.Save(cfg);
            _saved = ConfigStore.Copy(cfg);
        }
        catch (Exception e) { ShowError(ErrorKind.Save, Loc.Format("status.saveFailed", e.Message), Save); }
    }

    /// <summary>Shows the settings another instance saved (ConfigMerge) in this one's windows.</summary>
    /// <param name="monitorWasOn">AI monitoring before the merge, so only a switch the merge made runs its switch logic (#674).</param>
    private void SettingsTakenOver(bool monitorWasOn)
    {
        if (_saved.WslDistro != _cfg.WslDistro) { ResetAccountLimitsForDistro(); InvalidateCompactMetadata(); SystemUpdate.DistroChanged(); }
        foreach (var editor in _compactEditors.Values) editor.UpdateSettings(_cfg.AutoCompactSettings);
        RefreshCompactMode();
        foreach (var voiceName in new[] { nameof(VoicePushToTalkKey), nameof(VoiceSpeechModel), nameof(VoiceKeepModelWarm), nameof(VoiceAutoRewrite), nameof(VoiceAutoRewriteActive), nameof(VoiceRewriteContext), nameof(VoiceRewriteQuestions), nameof(VoiceAutoSubmit), nameof(VoiceAutoSubmitSeconds), nameof(AssistantVoice), nameof(AssistantMonitor), nameof(VoiceDevice), nameof(VoiceDeviceError) }) Raise(voiceName);
        AssistantChoiceChanged();
        MonitorSettingsTakenOver(monitorWasOn);
        if (_saved.AssistantReadAloud != _cfg.AssistantReadAloud || _saved.AssistantSpeechLanguage != _cfg.AssistantSpeechLanguage)
            SpeechSettingsChanged();
        if (_saved.AssistantSpeechMuted != _cfg.AssistantSpeechMuted) SpeechMuteChanged();
        if (_saved.AssistantSpeechGender != _cfg.AssistantSpeechGender) SpeechGenderChanged();
        if (_saved.AssistantSpeechVolume != _cfg.AssistantSpeechVolume) SpeechVolumeChanged();
        if (_saved.AssistantSpeechSource != _cfg.AssistantSpeechSource) SpeechSourceTakenOver();
        RefreshVoiceModelStatuses(updateStatusText: false);
        foreach (var name in new[] { nameof(WslDistro), nameof(LinuxTerminal), nameof(ProjectSearchRoot), nameof(CanResetProjectSearchRoot), nameof(Theme), nameof(SelectedTheme), nameof(SelectedLanguage),
            nameof(SelectedAppearance), nameof(SelectedAfterLaunch), nameof(SelectedHandoff), nameof(SelectedBoost), nameof(BoostMinutes), nameof(SelectedCloseButton), nameof(Notifications), nameof(ApprovalNotifications), nameof(IdleNotifications), nameof(SoundEffects), nameof(QuestionSound), nameof(SoundVolume), nameof(QuotaWarn), nameof(QuotaWarnUsedPercent), nameof(QuotaSaveNotice), nameof(QuotaSaveNoticeUsedPercent), nameof(AgentUsageReport), nameof(AgentUsageReportMinutes), nameof(AutoModelSwitch), nameof(SelectedCurrency), nameof(CurrencyRateText), nameof(HasCurrencyRateText), nameof(CurrencyNoRate), nameof(SelectedZoom), nameof(AutoUpdateClis), nameof(ShowTabLogo), nameof(ShowModelGauges), nameof(HasModelGauges), nameof(ShowShortcutHints), nameof(MainZoomAuto), nameof(TabStatusChannel), nameof(TabMessages), nameof(AutoClearIdle), nameof(AutoClearMinutes), nameof(CheckForUpdates), nameof(HideUnchecked), nameof(AutoRecoverWsl), nameof(ShowWsl), nameof(TerminalsHidden), nameof(TerminalLayout), nameof(TerminalPaneTabs) })
            Raise(name);
        if (_saved.HideUnchecked != _cfg.HideUnchecked) TabsChanged();
        if (_saved.ShowWsl != _cfg.ShowWsl) ApplyTerminalHide();
        foreach (var t in Tabs) t.RaiseColor();
        ClaudeAdvisorChanged();
        RaiseChannels();
        RaiseMainZoom();
        if (Money.Currency != Currencies.Normalize(_cfg.Currency)) { ApplyCurrency(); MoneyChanged(); }
        (Avalonia.Application.Current as App)?.ApplyTheme();
    }

    /// <summary>Saves the choices and opens the chosen tabs that are not already running; true on success.</summary>
    /// <param name="withContext">Whether tabs with context Close all saved (#378) start with it: the answer to the Start all question, or
    /// null for the setting (Ask counts as Always when nobody was asked, Never as no).</param>
    /// <remarks>Runs the whole start on the calling thread; the window uses <see cref="LaunchAsync"/>.</remarks>
    public bool Launch(bool? withContext = null) => LaunchAsync(withContext, work => Task.FromResult(work())).GetAwaiter().GetResult();

    /// <summary>
    /// Start all from the window (#383): like <see cref="Launch"/>, but the part that can block for seconds (reaching the WSL
    /// distribution, which a cold WSL first has to boot, the session files and starting the terminal) runs through
    /// <see cref="RunStartWork"/>, off the UI thread, so the window keeps drawing. Meanwhile <see cref="IsStarting"/> shows the
    /// progress and turns Start all off; a second press returns false.
    /// </summary>
    public Task<bool> LaunchAsync(bool? withContext = null) => LaunchAsync(withContext, RunStartWork);

    /// <summary>Runs a start's blocking part (#383): on the thread pool; tests replace it to hold or observe that part.</summary>
    internal Func<Func<StartOutcome>, Task<StartOutcome>> RunStartWork { get; set; } = work => Task.Run(work);

    private bool _isStarting;

    /// <summary>Start all is waiting for its blocking part (#383): the progress line shows and Start all is off.</summary>
    public bool IsStarting
    {
        get => _isStarting;
        private set
        {
            if (!Set(ref _isStarting, value)) return;
            foreach (var name in new[] { nameof(CanLaunch), nameof(LaunchLabel), nameof(CanCloseAll) }) Raise(name);
        }
    }

    /// <summary>Screenshots (--fake-starting): Start all as it waits for WSL; nothing starts.</summary>
    internal void ShowSampleStarting() { _startWaitsForWsl = true; IsStarting = true; }

    /// <summary>Whether the start's wait is mostly WSL booting: on Windows, and in the Windows sample screenshot on any host.</summary>
    private bool _startWaitsForWsl = OperatingSystem.IsWindows();

    /// <summary>The progress line while <see cref="IsStarting"/> (#383): on Windows the wait is mostly WSL booting.</summary>
    public string StartingText => Loc.Get(_startWaitsForWsl ? "launch.waitingWsl" : "launch.waitingTerminal");

    private async Task<bool> LaunchAsync(bool? withContext, Func<Func<StartOutcome>, Task<StartOutcome>> run)
    {
        if (IsClosingAll || IsStarting) return false;
        var all = Snapshot(forLaunch: true);
        var rows = Tabs.Zip(all.Tabs).Where(p => p.Second.Enabled && !p.First.IsAlive).ToList();
        var cfg = new AppConfig
        {
            WslDistro = all.WslDistro, LinuxTerminal = all.LinuxTerminal, ZoomPercent = all.ZoomPercent, Tabs = rows.Select(r => r.Second).ToList(),
        };
        var context = (withContext ?? Handoff.Default(_cfg.ContextHandoff))
            ? ResumeCandidates().ToDictionary(c => c.TabId) : null;
        // Running tabs joined from an earlier BoosterAI run keep their window: new tabs open next to them.
        var plan = PrepareStart(cfg, rows, _session?.WindowName, context: context);
        // WSL is checked first, in the same blocking part (#389): when it does not answer, no tab starts.
        var check = WslCheckFor(rows.Count);
        IsStarting = true;
        string error;
        StartOutcome outcome;
        try
        {
            outcome = await run(() => check?.Invoke() is { Ok: false } down ? new StartOutcome(plan.Session, new Dictionary<TabConfig, TabTrack?>(), "", down) : RunStart(plan));
            error = outcome.WslDown is null ? FinishStart(plan, outcome) : "";
        }
        finally { IsStarting = false; }
        if (outcome.WslDown is { } wsl)
        {
            Save();
            ShowWslDown(wsl, () => { if (LaunchFromWindow is { } again) again(); else Launch(withContext); });
            return false;
        }
        if (check is not null) WslDown.Hide();
        // Consume an accepted or declined offer. If the copy failed, keep the offer for a later start (#379).
        if (error == "")
        {
            foreach (var (_, tab) in rows)
                if (context?.ContainsKey(tab.Id) != true || tab.Prompt is not null) ResumeContext.Discard(tab.Id);
        }
        var resumed = rows.Where(r => r.Second.Prompt is not null).Select(r => r.First.Name.Trim()).ToList();
        Save();
        ShowLaunchOutcome(error, cfg.Tabs, () => { if (LaunchFromWindow is { } launch) launch(); else Launch(withContext); },
            resumed.Count == 0 ? "" : Loc.Format("resume.started", string.Join(", ", resumed)));
        return error == "";
    }

    /// <summary>The tabs Start all starts that have context Close all saved (#378), unless the handover setting is Never.</summary>
    internal IReadOnlyList<ResumeCandidate> ResumeCandidates()
    {
        if (Handoff.Normalize(_cfg.ContextHandoff) == Handoff.Never) return [];
        var now = DateTime.UtcNow;
        return [.. Tabs.Where(t => t.WillStart).Select(t => ResumeContext.Find(t.ToConfig(forLaunch: true), t.Name, now)).OfType<ResumeCandidate>()];
    }

    /// <summary>The Start all question (#378): the tabs with saved context, and the other tabs that start without.</summary>
    internal ChoiceQuestion ResumeQuestion()
    {
        var saved = ResumeCandidates();
        var ids = saved.Select(c => c.TabId).ToHashSet();
        return ChoiceQuestion.Resume(saved, Tabs.Where(t => t.WillStart && !ids.Contains(t.Id)).Select(t => t.Name));
    }

    /// <summary>Whether Start all asks about the saved context first (#378): the setting is Ask and a tab to start has some.</summary>
    internal bool AsksResume => Handoff.Normalize(_cfg.ContextHandoff) == Handoff.Ask && ResumeCandidates().Count > 0;

    /// <summary>For --screenshot: one of each common state, without starting anything.</summary>
    public void ShowSampleStatus()
    {
        (TabState State, int? Rc, Activity Activity)[] samples =
        [
            (TabState.Running, null, Activity.Busy),
            (TabState.Running, null, Activity.Watching),
            (TabState.CliExited, 0, Activity.Unknown),
            (TabState.Closed, null, Activity.Unknown),
            (TabState.CliExited, 1, Activity.Unknown),
            (TabState.Starting, null, Activity.Unknown),
        ];
        foreach (var (tab, sample) in Tabs.Where(t => t.Enabled).Zip(samples))
        {
            if (sample.State == TabState.CliExited && sample.Rc == 0 || sample.Activity == Activity.Watching)
            {
                var launched = tab.ToConfig(forLaunch: true);
                launched.NonInteractive = true;
                launched.Orkester = true;
                tab.LaunchedAs = launched;
            }
            tab.LaunchedAs ??= tab.ToConfig(forLaunch: true);
            tab.SetState(sample.State, sample.Rc, activity: sample.Activity,
                watchingSince: sample.Activity == Activity.Watching ? DateTimeOffset.UtcNow.AddMinutes(-12).ToUnixTimeMilliseconds() : null);
        }
    }

    /// <summary>
    /// For --screenshot --fake-new-subtab (#198): the last subtab of the first group as if just created while the others
    /// run, never opened, so its row shows the Start icon; returns it. Nothing is saved or started.
    /// </summary>
    public TabViewModel? ShowSampleNewSubTab()
    {
        var group = Tabs.FirstOrDefault(t => t.IsSubTab)?.Parent;
        if (Tabs.LastOrDefault(t => t.Parent is not null && t.Parent == group) is not { } tab) return null;
        tab.ResetSampleState();
        return tab;
    }

    /// <summary>Neutral explicit idle/input state for headless reload screenshots, with no live session or process.</summary>
    public void ShowSampleOrchestraIdle()
    {
        if (Tabs.FirstOrDefault(t => t.Enabled && t.Llm == "claude") is not { } tab) return;
        tab.HasOrkester = true;
        tab.Orkester = true;
        var launched = tab.ToConfig(forLaunch: true);
        launched.NonInteractive = false;
        tab.LaunchedAs = launched;
        var idle = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds();
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        tab.RefreshInputState(new TabLog(null, null, true, null, false, Activity: Activity.Idle)
        { InputReady = true, InputProtocol = 2, InputReadyAt = idle - 2000, BusyAt = idle - 1000, IdleAt = idle },
            DateTimeOffset.FromUnixTimeMilliseconds(idle).UtcDateTime);
    }

    /// <summary>
    /// For --screenshot --fake-long-status (#152): the longest fixed status texts, one per AI row, with the orchestra
    /// column shown, so the status column is as narrow as it gets at a given width. Rows beyond the samples stay as they are.
    /// </summary>
    public void ShowSampleLongStatus()
    {
        var now = DateTimeOffset.UtcNow;
        long Ago(int minutes) => now.AddMinutes(-minutes).ToUnixTimeMilliseconds();
        Action<TabViewModel>[] samples =
        [
            t => t.SetState(TabState.CliExited, 127),
            t => t.SetState(TabState.Running, null, activity: Activity.Idle, clearedAt: Ago(3)),
            t => { t.PendingRestart = true; t.SetState(TabState.Running, null, activity: Activity.Busy); },
            t =>
            {
                t.LaunchedAs = t.ToConfig(forLaunch: true);
                t.LaunchedAs.Orkester = t.LaunchedAs.NonInteractive = true;
                t.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: Ago(23 * 60 + 59)); // "Bevakar · 23 h 59 min" (#208)
            },
            t =>
            {
                t.LaunchedAs = t.ToConfig(forLaunch: true);
                t.LaunchedAs.Model = Catalog.ModelsFor(t.Llm).FirstOrDefault(m => m != t.Model) ?? "other-model";
                t.SetState(TabState.Running, null, activity: Activity.Busy);
            },
            t => t.SetState(TabState.Running, null),
            t => t.SetState(TabState.NotStarted, null),
            t => t.SetState(TabState.CliMissing, null),
            t => t.SetState(TabState.Closed, null),
        ];
        foreach (var (tab, sample) in Tabs.Where(t => t.Enabled && t.IsAi).Zip(samples))
        {
            tab.HasOrkester = true;
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            sample(tab);
        }
    }

    /// <summary>
    /// For --screenshot --fake-dots (#222, #286): one AI row per status dot shape, in a fixed order: working at a low, medium
    /// and high CPU level, an agent's turn without a CPU reading (the default level), then waiting, watching, starting, failed, closed.
    /// </summary>
    public void ShowSampleDots()
    {
        Action<TabViewModel>[] samples =
        [
            t => { t.SetCpuLevel(CpuLevel.Low, 0.15); t.SetState(TabState.Running, null, activity: Activity.Working); },
            t => { t.SetCpuLevel(CpuLevel.Medium, 0.9); t.SetState(TabState.Running, null, activity: Activity.Working); },
            t => { t.SetCpuLevel(CpuLevel.High, 2.8); t.SetState(TabState.Running, null, activity: Activity.Working); },
            t => t.SetState(TabState.Running, null, activity: Activity.Busy),
            t => t.SetState(TabState.Running, null, activity: Activity.Idle),
            t => t.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: DateTimeOffset.UtcNow.AddMinutes(-4).ToUnixTimeMilliseconds()),
            t => t.SetState(TabState.Starting, null),
            t => t.SetState(TabState.CliExited, 127),
            t => t.SetState(TabState.Closed, null),
        ];
        foreach (var (tab, sample) in Tabs.Where(t => t.Enabled && t.IsAi).Zip(samples))
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            sample(tab);
        }
    }

    /// <summary>
    /// For --screenshot --fake-resources (#322): working rows by heavy resource, in a fixed order: none (an agent's turn), CPU,
    /// memory, CPU and memory at the medium level, CPU and memory at the high level, CPU at the high level, then (#335) GPU alone
    /// (WSL's whole share, as on Windows), CPU and GPU, all three at the high level, and GPU alone as a tab's own share (Linux DRM).
    /// </summary>
    public void ShowSampleResources()
    {
        const long gib = 1L << 30;
        Action<TabViewModel>[] samples =
        [
            t => t.SetCpuLevel(CpuLevel.Low, 0.15, gib / 2),
            t => t.SetCpuLevel(CpuLevel.Medium, 0.9, gib),
            t => t.SetCpuLevel(CpuLevel.Low, 0.2, (long)(6.1 * gib), memoryHigh: true),
            t => t.SetCpuLevel(CpuLevel.Medium, 0.85, (long)(4.2 * gib), memoryHigh: true),
            t => t.SetCpuLevel(CpuLevel.High, 2.8, (long)(7.5 * gib), memoryHigh: true),
            t => t.SetCpuLevel(CpuLevel.High, 3.1, gib),
            t => t.SetCpuLevel(CpuLevel.Low, 0.12, gib, gpuShare: 0.78, gpuHigh: true, gpuWholeWsl: true),
            t => t.SetCpuLevel(CpuLevel.Medium, 0.95, gib, gpuShare: 0.64, gpuHigh: true, gpuWholeWsl: true),
            t => t.SetCpuLevel(CpuLevel.High, 2.4, (long)(5.3 * gib), memoryHigh: true, gpuShare: 0.91, gpuHigh: true, gpuWholeWsl: true),
            t => t.SetCpuLevel(CpuLevel.Low, 0.18, gib, gpuShare: 0.55, gpuHigh: true),
        ];
        foreach (var (tab, sample) in Tabs.Where(t => t.Enabled && t.IsAi).Zip(samples))
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            sample(tab);
            // The tooltip names the busiest process (its CPU figure is the load line's, #333).
            for (var i = 0; i < TabCpu.Readings; i++) tab.Cpu.Update(new CpuSample(0.9, "node", 0.9), DateTime.UtcNow);
            tab.SetState(TabState.Running, null, activity: Activity.Working);
        }
    }

    /// <summary>For --screenshot --fake-changed: the first tab runs a turn with another model than the one now chosen.</summary>
    public void ShowSampleChange()
    {
        if (Tabs.FirstOrDefault(t => t.Enabled && t.IsAi) is not { } tab) return;
        var launched = tab.ToConfig(forLaunch: true);
        launched.Model = Catalog.ModelsFor(tab.Llm).FirstOrDefault(m => m != tab.Model) ?? Catalog.StandardModel;
        tab.LaunchedAs = launched;
        tab.SetState(TabState.Running, null, activity: Activity.Busy);
    }

    /// <summary>
    /// For --screenshot --fake-peek [N]: the Nth tab with a live or error status (0: the first); returns it so its popup can be opened.
    /// </summary>
    public TabViewModel? ShowSamplePeek(int index = 0) =>
        Tabs.Where(t => t.HasStatus && (t.IsExitError || t.IsRunning)).ElementAtOrDefault(index);

    /// <summary>For --screenshot --fake-denied: the first enabled tab had "git status &amp;&amp; gh auth status" denied.</summary>
    public void ShowSampleDenial()
    {
        if (Tabs.FirstOrDefault(t => t.Enabled) is not { } tab) return;
        tab.SetState(TabState.Denied, 0, ["git", "gh"]);
        Denial.Offer(["git", "gh"], [tab.Name.Trim()]);
    }

    /// <summary>
    /// Restarts a running tab whose LLM or model changed, in the same tab: queues the new CLI for the tab's
    /// bs_next, then stops the old CLI. Its conversation is kept for a model change (claude, codex).
    /// </summary>
    /// <summary>Stops the CLI in the foreground of a tab's shell for an in-place restart; tests replace it so no process is signalled.</summary>
    internal Action<int, string> StopTabForeground { get; set; } = Launcher.StopForeground;

    /// <summary>
    /// A poll's reading of a tab waiting to restart: restarts it once its CLI is idle. A waiting model switch (#279) also counts the
    /// agent's own idle, done or blocked status as idle; it never restarts while the agent works or its activity is unknown.
    /// </summary>
    internal void RestartWhenIdle(TabViewModel row, TabState state, Activity activity, TabLog? log = null)
    {
        // A permission prompt waits for the user (#295): never idle, whatever the agent's status says. Before its CLI has started,
        // the tab runs its logo or CLI update (#364), which the restart would interrupt: it waits for the CLI.
        if (!row.PendingRestart || state != TabState.Running || row.ApprovalAt is not null || TabViewModel.BeforeCli(log ?? row.InputLog)) return;
        if (activity == Activity.Idle || row.PendingSwitch is not null && ModelSwitch.ActivityOf(activity, row.Channel.Status) == SwitchActivity.Idle)
            RestartChanged(row, log);
    }

    /// <param name="log">The poll's fresh reading of the tab's log; the latest one the row saw when null.</param>
    public void RestartChanged(TabViewModel tab, TabLog? log = null)
    {
        DismissRecoveredStatus();
        tab.PendingRestart = false;
        if (IsClosingAll || tab.IsClosing || tab.Restarting || !tab.IsChanged || tab.LaunchedAs is not { } launched) return;
        // Before its CLI has started, the tab's shell runs its logo or CLI update (#364). Stopping that would throw the update
        // away (no stamp) and run it again in the restart, which then outlasts its limit: the restart waits for the CLI instead.
        if (TabViewModel.BeforeCli(log ?? tab.InputLog)) { tab.PendingRestart = true; return; }
        var next = tab.ToConfig(forLaunch: true);
        var error = Launcher.Validate([next]);
        if (error != "") { ShowError(ErrorKind.InvalidTab, error); return; }
        if (tab.Session is null || tab.Track is null || tab.ShellPid is null)
        {
            ShowError(ErrorKind.RestartUnavailable, Loc.Get("err.restartInPlace"), tab: tab);
            return;
        }
        try
        {
            // A switch to another agent or account (#279) starts fresh with the continuation prompt instead of keeping the conversation.
            var prompt = tab.SwitchPrompt;
            var resume = prompt is null && tab.RestartResumes;
            var restarted = RestartTrack(tab.Track!);
            // The context handover (#375, #414): the answer to the question or checkbox, else the setting (ask counts as always here).
            var handoff = !resume && (tab.SendContext ?? Handoff.Default(_cfg.ContextHandoff)) && Handoff.Applies(launched, next)
                ? Handoff.For(restarted, Launcher.InWsl(launched), Launcher.InWsl(next), tab.CliStartAt, BuildHandoffContext(launched, next)) : null;
            tab.SendContext = null;
            tab.HandoffFile = null;
            if (handoff is not null)
            {
                // A session directory that cannot take the script never blocks the restart: the CLI starts without a handover.
                try { tab.HandoffFile = Handoff.Prepare(tab.Session!, restarted.Id); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    tab.HandoffFile = Path.Combine(tab.Session!.Directory, Handoff.FileName(restarted.Id));
                    handoff = null;
                }
            }
            tab.Session!.QueueNext(restarted.Id, Launcher.RestartScript(next, restarted, resume, prompt, handoff: handoff));
            tab.QueuedRestart(tab.CliStartAt);
            tab.Session.SaveFlags(restarted);
            tab.Restarted(restarted);
            tab.BeginRestart(TabViewModel.RestartInPlaceLimit, tab.CliStartAt, DateTime.UtcNow);
            var pid = tab.ShellPid!.Value;
            var distro = _cfg.WslDistro;
            var stop = StopTabForeground;
            Task.Run(() => stop(pid, distro));
            tab.LaunchedAs = next;
            tab.Session.SaveTab(tab.Track.Id, next);
            tab.RaiseRestartTip();
            ShowStatus(Loc.Format(resume ? "status.restartedResume" : prompt is not null ? "status.switched" : "status.restarted", tab.Name.Trim(), next.Llm,
                next.Model == Catalog.StandardModel ? Loc.Get("restart.standardModel") : next.Model));
            if (prompt is not null) SwitchRestarted(tab);
            Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            tab.EndRestart();
            ShowError(ErrorKind.Restart, Loc.Format("err.launch", e.Message), () => RestartChanged(tab), tab);
        }
    }

    /// <summary>A restart that did not get through (#310): the row leaves Restarting, the error offers the buttons' retry.</summary>
    private void RestartFailed(TabViewModel tab, string error, bool takenBack = false)
    {
        // The idle-shell wake runs off-thread. Closing the tab may already have abandoned this restart (#423).
        if (!tab.RestartQueued) return;
        tab.EndRestart();
        if (takenBack) tab.ClearQueuedRestart();
        ShowError(ErrorKind.Restart, error, () => Restart(tab), tab);
    }

    /// <summary>
    /// The poll's step of a restart under way (#310): the new cli-start ends it (Running), a failed or vanished tab or the
    /// limit ends it with today's "did not get through" error, with ↻ and Continue back. Returns what happened.
    /// </summary>
    internal RestartProgress AdvanceRestart(TabViewModel row, TabState state, TabLog? log, DateTime nowUtc)
    {
        var progress = row.CheckRestart(state, log, nowUtc);
        if (progress == RestartProgress.None) return progress;
        row.EndRestart();
        // The handover step runs before the new CLI starts (#375): by its cli-start the digest is there, or it did not come.
        if (row.HandoffFile is { } handoff)
        {
            row.HandoffFile = null;
            if (progress == RestartProgress.Started)
                ShowStatus(Loc.Format(File.Exists(handoff) ? "handoff.done" : "handoff.none", row.Name.Trim()));
        }
        if (progress != RestartProgress.Started)
            ShowError(ErrorKind.Restart, Loc.Format("err.restartUndelivered", row.Name.Trim()), () => Restart(row), row);
        return progress;
    }

    /// <summary>Tabs the per-tab restart button is offered on.</summary>
    public int RestartableCount => Tabs.Count(t => t.CanRestart);
    /// <summary>Start's "Restart all" sits beside it from two restartable tabs (one has its own button).</summary>
    public bool CanRestartAll => !IsClosingAll && RestartableCount >= 2;
    public string RestartAllLabel => Loc.Format("restartAll.label", RestartableCount);

    /// <summary>
    /// What "Restart all" does: tabs that restart without interrupting anything (ended or unchanged ones, and changed ones
    /// whose CLI is idle) and changed tabs that work on a turn, which need one combined question. A changed tab already
    /// waiting for idle stays queued.
    /// </summary>
    internal (List<TabViewModel> Now, List<TabViewModel> Busy) PlanRestartAll()
    {
        List<TabViewModel> now = [], busy = [];
        foreach (var t in Tabs.Where(t => t.CanRestart))
        {
            if (!t.IsChanged || t.Activity == Activity.Idle) now.Add(t);
            else if (!t.PendingRestart) busy.Add(t);
        }
        return (now, busy);
    }

    /// <summary>Restarts the planned tabs like their own buttons; busy ones per the answer to the combined question.</summary>
    internal void RestartAll((List<TabViewModel> Now, List<TabViewModel> Busy) plan, RestartChoice busy)
    {
        if (IsClosingAll || busy == RestartChoice.Cancel && plan.Busy.Count > 0) return;
        // Like each row's ↻ (#319): an ended tab with a conversation continues it and sends its start command into it.
        List<(TabViewModel Row, TabConfig Tab)> closed = [], continued = [];
        foreach (var t in plan.Now)
        {
            if (t.IsChanged) RestartChanged(t);
            else if (t.LaunchedAs is { } launched)
            {
                var resume = t.ContinuesOnRestart;
                if (!RestartExited(t, launched, resume)) (resume ? continued : closed).Add((t, launched));
            }
        }
        // Closed tabs open again together, in one new window, instead of one window per tab; continued ones in their own call.
        // One WSL check for both (#389), so the second does not find the first one's check still running.
        ReopenWhenWslAnswers([(closed, false), (continued, true)]);
        foreach (var t in plan.Busy)
            RestartChanged(t);
    }

    /// <summary>For --screenshot --fake-restartable: the first AI tabs have ended, so the tab buttons offer a restart.</summary>
    public void ShowSampleRestartable(int count)
    {
        foreach (var tab in Tabs.Where(t => t.Enabled && t.IsAi).Take(count))
        {
            tab.LaunchedAs ??= tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.CliExited, 0);
        }
    }

    /// <summary>For --screenshot --fake-restarting (#310): the first AI tab asked for a restart that is not through yet, the second has ended.</summary>
    public void ShowSampleRestarting()
    {
        foreach (var (tab, restarting) in Tabs.Where(t => t.Enabled && t.IsAi).Take(2).Select((t, i) => (t, i == 0)))
        {
            tab.LaunchedAs ??= tab.ToConfig(forLaunch: true);
            tab.SetState(restarting ? TabState.Running : TabState.CliExited, restarting ? null : 0, activity: restarting ? Activity.Idle : Activity.Unknown);
            if (restarting) tab.BeginRestart(TabViewModel.RestartInPlaceLimit, null, DateTime.UtcNow);
        }
    }

    /// <summary>Reuses an exited CLI's verified shell, otherwise opens the original choices again.</summary>
    public void Restart(TabViewModel tab, bool resume = false)
    {
        if (IsClosingAll || tab.IsClosing || tab.Restarting || tab.LaunchedAs is not { } launched || (resume && !tab.CanContinueClosed)) return;
        if (RestartExited(tab, launched, resume)) return;
        RestartClosed([(tab, launched)], resume);
    }

    /// <summary>
    /// Start on one row (#198): opens only this tab, through the same path as a reopened closed tab, so it joins the
    /// session's terminal window when one exists; before any session it opens a new window, like Start with only this
    /// tab ticked. Its tick is left as it is and no other tab is started.
    /// </summary>
    public void StartTab(TabViewModel tab)
    {
        if (IsClosingAll || !tab.CanStart) return;
        StartOne(tab);
    }

    /// <summary>Starts a never-opened tab or reopens a closed/lost tab when picked from a multi-pane terminal picker (#416).</summary>
    internal void StartOrReopenTab(TabViewModel tab)
    {
        if (IsClosingAll || tab.IsClosing || tab.HasOpenTerminal) return;
        if (tab.CanStart) StartOne(tab, Loc.Format("status.startingTicked", tab.Name.Trim()));
        else if (tab.CanRestart) Restart(tab, resume: tab.ContinuesOnRestart);
        else StartOne(tab, Loc.Format("status.startingTicked", tab.Name.Trim()));
    }

    /// <summary>
    /// A session runs: at least one tab is open in its terminal window (#339). Ticking a row that is not open then starts it
    /// (see <see cref="TabViewModel.RequestTick"/>); without one, ticking only changes what the next Start includes.
    /// </summary>
    internal bool SessionRunning => _session is { } session && LiveRows(session).Count > 0;

    /// <summary>The open tabs changed: each checkbox's tip says again whether ticking starts the tab (#339).</summary>
    internal void SessionTipsChanged()
    {
        foreach (var tab in Tabs) tab.RaiseOpenTip();
    }

    /// <summary>
    /// A row ticked while the session runs (#339): it starts at once, alone, through Start one tab's path (#198), also when an
    /// earlier run of it has closed. A tab that is open (starting, running, or an exited CLI in its idle shell) is left alone.
    /// </summary>
    internal void StartTicked(TabViewModel tab)
    {
        if (IsClosingAll || tab.IsClosing || tab.CanShowTerminalState || !SessionRunning) return;
        StartOne(tab, Loc.Format("status.startingTicked", tab.Name.Trim()));
    }

    private void StartOne(TabViewModel tab, string success = "")
    {
        var config = tab.ToConfig(forLaunch: true);
        config.Enabled = true;
        var cfg = new AppConfig { WslDistro = _cfg.WslDistro, LinuxTerminal = _cfg.LinuxTerminal, ZoomPercent = _cfg.ZoomPercent, Tabs = [config] };
        void Retry() { if (success == "") StartTab(tab); else StartTicked(tab); }
        StartWhenWslAnswers(1, () =>
        {
            var error = Start(cfg, [(tab, config)], _session?.WindowName);
            Save();
            ShowLaunchOutcome(error, cfg.Tabs, Retry, success);
        }, Retry);
    }

    /// <summary>An in-place restart starts the CLI with the current settings, like a new start (#291: recorded with SaveFlags); Headless stays as the tab's shell was started (#576).</summary>
    private TabTrack RestartTrack(TabTrack track) =>
        track with { UpdateClis = _cfg.AutoUpdateClis, AutoClear = _cfg.AutoClearIdle, Logo = _cfg.ShowTabLogo, StatusChannel = _cfg.TabStatusChannel };

    internal static bool CanRestartExited(TabLog? log, Func<int, long?>? live) =>
        log is { CanRestartExited: true, CliExit: not null } && live is not null && TabSession.IsAlive(log, live);

    // Returns true when handled, including validation/queue errors: never open a duplicate after an error.
    private bool RestartExited(TabViewModel tab, TabConfig launched, bool resume)
    {
        if (tab.Session is not { } session || tab.Track is not { } track) return false;
        TabLog? log;
        try { log = session.ReadLog(track.Id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowError(ErrorKind.Restart, Loc.Format("err.launch", e.Message), () => Restart(tab, resume), tab);
            return true;
        }
        var live = TabLiveness(_cfg.WslDistro);
        if (!CanRestartExited(log, live)) return RestartLiveShell(tab, session, track, log, live);
        DismissRecoveredStatus();
        launched = WithCurrentCompact(launched);
        var error = Launcher.Validate([launched]);
        var invalid = error != "";
        try
        {
            if (error == "")
            {
                var restarted = RestartTrack(track);
                session.QueueNext(track.Id, Launcher.RestartScript(launched, restarted, resume, resumeCommand: resume));
                tab.QueuedRestart(log!.CliStartAt);
                session.SaveFlags(restarted);
                tab.Restarted(restarted);
                tab.LaunchedAs = launched;
                MarkUsageStart(tab.Llm, tab.QuotaAccountKey);
                session.SaveTab(track.Id, launched);
                tab.BeginRestart(TabViewModel.RestartInPlaceLimit, log!.CliStartAt, DateTime.UtcNow);
                tab.RaiseRestartTip();
                var distro = _cfg.WslDistro;
                var name = tab.Name.Trim();
                // The idle child may still be starting after cli-exit (it sources ~/.bashrc first). Its own PID/start
                // time prevents a delayed wake from interrupting the newly restarted CLI; a restart it cannot deliver
                // is taken back and reported, never run later by surprise.
                Task.Run(() =>
                {
                    try
                    {
                        if (!Launcher.WakeIdleShell(track, distro))
                            Dispatcher.UIThread.Post(() => RestartFailed(tab, Loc.Format("err.restartUndelivered", name), takenBack: true));
                    }
                    catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
                    {
                        Dispatcher.UIThread.Post(() => RestartFailed(tab, Loc.Format("err.launch", e.Message)));
                    }
                });
                tab.PendingRestart = false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            tab.EndRestart();
            error = Loc.Format("err.launch", e.Message);
        }
        if (invalid) ShowError(ErrorKind.InvalidTab, error);
        else if (error != "") ShowError(ErrorKind.Restart, error, () => Restart(tab, resume), tab);
        else ShowStatus(resume
            ? Loc.Format("status.restartedResume", tab.Name.Trim(), launched.Llm,
                launched.Model == Catalog.StandardModel ? Loc.Get("restart.standardModel") : launched.Model)
            : "");
        return true;
    }

    /// <summary>Reads which processes live in the tabs' Linux (TabSession.Liveness); tests replace it with a fake /proc.</summary>
    internal Func<string, Func<int, long?>?> TabLiveness { get; set; } = TabSession.Liveness;

    /// <summary>
    /// What the latest status poll read off the UI thread about the watched shells (#612): each shell PID's start time (null: not
    /// alive), and whether /proc could be read at all. Null until a poll has answered or after the distribution changed.
    /// </summary>
    private sealed record PolledLiveness(string Distro, bool ProcReadable, IReadOnlyDictionary<int, long?> Starts);
    private PolledLiveness? _polledLiveness;

    /// <summary>The /proc the status poll reads (#683); null: the distribution's (<see cref="ProcSnapshot.Root"/>). Tests point it at a fake one.</summary>
    internal string? PollProcRoot { get; set; }
    /// <summary>How the status poll reads /proc (#683); tests count the reads.</summary>
    internal ProcFiles PollProcFiles { get; set; } = ProcFiles.Real;

    /// <summary>
    /// The status poll's liveness (#683), which reads each shell at most once per poll: a shell the poll's tree scan
    /// <paramref name="scan"/> read is answered from it; any other (all of them without a scan) is read once and remembered.
    /// Null, as <see cref="TabSession.Liveness(string)"/>, when /proc cannot be read at all.
    /// </summary>
    private static Func<int, long?>? PollLiveness(ProcSnapshot? scan, string proc, ProcFiles files)
    {
        var read = new Lazy<Func<int, long?>?>(() => TabSession.Liveness(proc, files), LazyThreadSafetyMode.None);
        if (scan is null && read.Value is null) return null;
        var known = new Dictionary<int, long?>();
        return pid =>
        {
            if (scan is not null && scan.Covers(pid)) return scan.Processes.TryGetValue(pid, out var p) ? p.StartTime : null;
            if (!known.TryGetValue(pid, out var start)) known[pid] = start = read.Value?.Invoke(pid);
            return start;
        };
    }

    /// <summary>
    /// Liveness for checks that run on the UI thread (#612): the context commands, also those the poll's own application sends when a tab
    /// turns idle, and the orchestra reload. <see cref="TabSession.Liveness"/> reads <c>\\wsl.localhost\&lt;distro&gt;\proc</c> on
    /// Windows, a 9P round trip that can stall for seconds while WSL is busy or starting and froze the window. The latest poll's reading
    /// answers instead (at most one poll interval old); only a shell the poll has not seen yet falls back to <see cref="TabLiveness"/>.
    /// </summary>
    internal Func<int, long?>? UiLiveness(int? shellPid)
    {
        if (_polledLiveness is { } polled && polled.Distro == _cfg.WslDistro)
        {
            if (!polled.ProcReadable) return null;
            if (shellPid is { } pid && polled.Starts.ContainsKey(pid)) return p => polled.Starts.GetValueOrDefault(p);
        }
        return TabLiveness(_cfg.WslDistro);
    }

    /// <summary>
    /// ↻ or "Try again" on a row whose shell still lives but cannot take a restart in its idle shell (#364): the row never opens in
    /// a second tab then. A restart the shell already runs (one BoosterAI queued, the steps before its CLI, its CLI update) is waited
    /// for again, and a queued one whose CLI was never stopped gets the stop again. A running CLI is restarted in place when its
    /// choices changed and is otherwise the restart that got through. Returns false when the shell is gone, its window was closed
    /// or its liveness cannot be read: the row then opens again in a new tab.
    /// </summary>
    private bool RestartLiveShell(TabViewModel tab, TabSession session, TabTrack track, TabLog? log, Func<int, long?>? live)
    {
        if (log is null || live is null || tab.WindowClosed || !TabSession.IsAlive(log, live)) return false;
        var name = tab.Name.Trim();
        bool queued;
        try { queued = session.HasNext(track.Id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { queued = true; }
        var cliRuns = log is { CliStarted: true, CliExit: null };
        if (cliRuns && !queued)
        {
            if (tab.IsChanged) RestartChanged(tab);
            else ShowStatus(Loc.Format("status.restartRunning", name));
            return true;
        }
        if (cliRuns || log.CliExit is null || log.NextAt is not null || log.UpdatingSince is not null || tab.RestartQueued || queued)
        {
            DismissRecoveredStatus();
            tab.BeginRestart(TabViewModel.RestartInPlaceLimit, log.CliStartAt, DateTime.UtcNow);
            if (cliRuns && tab.ShellPid is { } pid)
            {
                var distro = _cfg.WslDistro;
                var stop = StopTabForeground;
                Task.Run(() => stop(pid, distro));
            }
            ShowStatus(Loc.Format("status.restartWaiting", name));
            return true;
        }
        ShowError(ErrorKind.RestartUnavailable, Loc.Format("err.restartBusy", name), tab: tab);
        return true;
    }

    private TabConfig WithCurrentCompact(TabConfig tab)
    {
        if (tab.CompactTokens == CompactTokens(tab.Llm, tab.Model, tab.Orkester, tab.AccountDirectory)) return tab;
        var copy = ConfigStore.Copy(new AppConfig { Tabs = [tab] }).Tabs[0];
        copy.CompactTokens = CompactTokens(tab.Llm, tab.Model, tab.Orkester, tab.AccountDirectory);
        return copy;
    }

    private void RestartClosed(IReadOnlyList<(TabViewModel Row, TabConfig Tab)> rows, bool resume = false) => ReopenWhenWslAnswers([(rows, resume)]);

    /// <summary>Opens closed tabs again, each group in one call, once WSL answered the check before the start (#389).</summary>
    private void ReopenWhenWslAnswers(IReadOnlyList<(IReadOnlyList<(TabViewModel Row, TabConfig Tab)> Rows, bool Resume)> groups)
    {
        groups = groups.Where(g => g.Rows.Count > 0).ToList();
        if (groups.Count == 0) return;
        StartWhenWslAnswers(groups.Sum(g => g.Rows.Count), () => { foreach (var (rows, resume) in groups) ReopenClosed(rows, resume); },
            () => ReopenWhenWslAnswers(groups));
    }

    private void ReopenClosed(IReadOnlyList<(TabViewModel Row, TabConfig Tab)> rows, bool resume)
    {
        rows = rows.Select(r => (r.Row, WithCurrentCompact(r.Tab))).ToList();
        var cfg = new AppConfig { WslDistro = _cfg.WslDistro, LinuxTerminal = _cfg.LinuxTerminal, ZoomPercent = _cfg.ZoomPercent, Tabs = rows.Select(r => r.Tab).ToList() };
        var error = Start(cfg, rows, _session?.WindowName, resume);
        if (error == "")
            foreach (var (row, _) in rows) row.BeginRestart(TabViewModel.RestartReopenLimit, null, DateTime.UtcNow);
        var first = rows[0];
        ShowLaunchOutcome(error, cfg.Tabs, () => RestartClosed(rows, resume), resume
            ? Loc.Format("status.restartedResume", first.Row.Name.Trim(), first.Tab.Llm,
                first.Tab.Model == Catalog.StandardModel ? Loc.Get("restart.standardModel") : first.Tab.Model)
            : "");
    }

    private TabSession? _session;

    /// <summary>
    /// The command that shows <paramref name="tab"/>'s terminal tab (#213): its index in the session window from a fresh
    /// snapshot, or the saved order without one (#336, see <see cref="TerminalFocus"/>); null when it is not certain.
    /// Takes the snapshot synchronously; the row click uses <see cref="ShowTerminal"/>, which takes it off the UI thread.
    /// </summary>
    internal TerminalFocus.Command? FocusCommand(TabViewModel tab) =>
        FocusRequest(tab) is { } request ? TerminalFocus.Resolve(request, TerminalOrder.Read, TerminalFocus.Windows).Command : null;

    /// <summary>Switches to the tab's terminal tab (see <see cref="ShowTerminalTab"/>); false when there is nothing to show.</summary>
    public bool ShowTerminal(TabViewModel tab) => ShowTerminalTab(tab);
    private DispatcherTimer? _poll;
    private bool _polling;
    private readonly TabTitles.Refresher _titleRefresher = new();
    /// <summary>The clock the title refresh (#492) is timed by; tests move it past the interval.</summary>
    internal Func<DateTime> TitleClock { get; set; } = () => DateTime.UtcNow;
    private bool _disposed;
    /// <summary>Notices a closed session window (#283); tests replace its lookups.</summary>
    internal TerminalWindows TerminalWindows { get; } = new();
    /// <summary>The previous poll's /proc scan, the baseline for each tab's CPU share (#215); null: none yet.</summary>
    private ProcSnapshot? _procs;
    /// <summary>The previous poll's GPU scan (#335), the baseline for DRM busy times and the WSL scan's reuse; null: none.</summary>
    private GpuSnapshot? _gpu;

    /// <summary>Launches with a status log per tab (one session per window) and starts watching, all on the calling thread.</summary>
    private string Start(AppConfig cfg, IReadOnlyList<(TabViewModel Row, TabConfig Tab)> rows, string? window, bool resume = false,
        IReadOnlyDictionary<string, ResumeCandidate>? context = null)
    {
        // Start all's blocking part may still run (#383): another start now would make a second session or join the wrong window.
        if (IsStarting) return Loc.Get("err.launchBusy");
        var plan = PrepareStart(cfg, rows, window, resume, context);
        return FinishStart(plan, RunStart(plan, hostChecked: true));
    }

    /// <summary>
    /// What a start's blocking part needs (#383), read from the view model on the UI thread: <see cref="RunStart"/> touches
    /// no view-model state, so it can run on another thread.
    /// </summary>
    internal sealed record StartPlan(AppConfig Config, IReadOnlyList<(TabViewModel Row, TabConfig Tab)> Rows, string? Window, bool Resume,
        IReadOnlyDictionary<string, ResumeCandidate>? Context, TabSession? Session, string Distro, bool UpdateClis, bool AutoClear, bool Logo,
        bool StatusChannel, bool Hidden = false);

    /// <summary>A start's blocking part's result: the session (null when it could not be made), each tab's track and the error ("" on success).</summary>
    /// <remarks><paramref name="WslDown"/>: WSL did not answer the check before the start (#389), so nothing was started.</remarks>
    internal sealed record StartOutcome(TabSession? Session, IReadOnlyDictionary<TabConfig, TabTrack?> Tracks, string Error, WslProbeOutcome? WslDown = null);

    private StartPlan PrepareStart(AppConfig cfg, IReadOnlyList<(TabViewModel Row, TabConfig Tab)> rows, string? window, bool resume = false,
        IReadOnlyDictionary<string, ResumeCandidate>? context = null)
    {
        DismissRecoveredStatus();
        return new(cfg, rows, window, resume, context, _session, _cfg.WslDistro, _cfg.AutoUpdateClis, _cfg.AutoClearIdle, _cfg.ShowTabLogo, _cfg.TabStatusChannel,
            Hidden: TerminalsHidden && TerminalHider.Supported);
    }

    /// <summary>
    /// The part of a start that can block for seconds (#383), so it may run off the UI thread: a new session reads the distribution's
    /// /proc (Liveness, then CleanUp per old session), which on Windows makes a cold WSL boot first; the session's files and each tab's
    /// track are written; the resume context is copied; the terminal is started (zoom profile under a lock, wt.exe or the Linux terminal).
    /// </summary>
    private static StartOutcome RunStart(StartPlan plan, bool hostChecked = false)
    {
        if (!hostChecked && !Launcher.WslHostReady(plan.Distro, plan.Hidden))
            return new(plan.Session, new Dictionary<TabConfig, TabTrack?>(), Loc.Get("err.wslPython"));
        var session = plan.Session;
        try { session ??= new TabSession(TabSession.DefaultRoot, DateTime.Now, TabSession.Liveness(plan.Distro)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { session = null; }
        var headless = plan.Hidden && (OperatingSystem.IsWindows() || Launcher.CanRunHeadless());
        var tracks = plan.Rows.ToDictionary(r => r.Tab, r => session?.NewTrack(plan.UpdateClis, plan.AutoClear, plan.Logo, plan.StatusChannel, headless));
        if (plan.Context is { } context && session is not null)
        {
            foreach (var (_, tab) in plan.Rows)
            {
                if (tracks[tab] is { } track && context.TryGetValue(tab.Id, out var candidate)
                    && ResumeContext.CopyToSession(candidate, session, track) is { } copy)
                    tab.Prompt = ResumeContext.Prompt(copy);
            }
        }
        var target = plan.Window ?? session?.WindowName ?? "new";
        var error = Launcher.Launch(plan.Config, track: t => tracks.GetValueOrDefault(t), window: target, resume: plan.Resume, hidden: plan.Hidden);
        return new(session, tracks, error);
    }

    /// <summary>Back on the UI thread: takes the session and marks the started rows, or reports the error.</summary>
    private string FinishStart(StartPlan plan, StartOutcome outcome)
    {
        _session = outcome.Session;
        var (cfg, rows, tracks) = (plan.Config, plan.Rows, outcome.Tracks);
        var target = plan.Window ?? _session?.WindowName ?? "new";
        // The window's tabs before this launch (#254): the new ones are appended after them.
        var before = _session is { } current && target == current.WindowName ? WindowRows(current).Select(t => t.TrackId!).ToList() : null;
        var error = outcome.Error;
        if (error != "")
        {
            if (_cfg.Notifications && AllowInfoNotification()) Notifier.Show("BoosterAI", error);
            if (AllowInfoNotification()) PlaySound(SoundEffect.Error);
            return error;
        }
        foreach (var (row, tab) in rows)
        {
            if (tracks[tab] is not { } track) continue;
            _session!.SaveTab(track.Id, tab);
            row.LaunchedAs = tab;
            row.Session = _session;
            row.Track = track;
            row.ShellPid = null;
            MarkUsageStart(row.Llm, row.QuotaAccountKey);
            row.PendingRestart = false;
            row.EndRestart();
            row.LaunchedAt = DateTime.UtcNow;
            row.RaiseRestartTip();
            row.SetState(TabState.Starting, null);
        }
        UpdateTabPeers(); // before the agents ask for their tools
        // Windows Terminal shows a hidden window for a new tab, and a new window appears visible (#384).
        KeepTerminalsHidden();
        if (!plan.Hidden && before is not null && TerminalOrder.Supported)
            TabsAppended(_session!, before, TabGroups.Flatten(cfg.Tabs).Where(t => t.Enabled).Select(t => tracks.GetValueOrDefault(t)?.Id).OfType<string>().ToList());
        StartPolling();
        TabsChanged();
        return "";
    }

    private void StartPolling()
    {
        if (_disposed) return;
        _poll ??= new DispatcherTimer(PollInterval, DispatcherPriority.Background, (_, _) => PollTick());
        _poll.Start();
        PollingStarted = true;
    }

    /// <summary>True once a launch or rejoin started the status poll; tests set it instead of starting the timer.</summary>
    internal bool PollingStarted { get; set; }

    /// <summary>The status poll rate while the window is visible.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    /// <summary>The status poll rate while the window is hidden, minimised or covered (#497): status, notifications and automatic actions still run, later.</summary>
    internal static readonly TimeSpan HiddenPollInterval = TimeSpan.FromSeconds(8);
    internal Func<DateTime> PollClock { get; set; } = () => DateTime.UtcNow;
    private DateTime _lastPollAt = DateTime.MinValue;

    /// <summary>The timer's tick: every tick while the window is visible, one in four (at most every 8 s) while it is not.</summary>
    internal void PollTick()
    {
        using var uiActivity = UiActivity.Enter("status-poll");
        AdvanceAnswerReceipts(Environment.TickCount64);
        // #678: AI monitoring's notice goes when its time is up, on every tick (also while the window is hidden).
        MonitorToastTick();
        var now = PollClock();
        // A second of slack: a tick a little early must not push the next poll out to 10 s.
        if (!Visible() && now - _lastPollAt < HiddenPollInterval - TimeSpan.FromSeconds(1)) return;
        _lastPollAt = now;
        Poll();
    }

    /// <summary>The window was shown or activated again: one poll at once, and the visible rate returns with the next tick (#497).</summary>
    internal void PollNowIfStale()
    {
        // Only while the poll is running: a window activated before any tab is watched must not start one of its own.
        if (!PollingStarted) return;
        var now = PollClock();
        if (now - _lastPollAt < TimeSpan.FromSeconds(1)) return;
        _lastPollAt = now;
        Poll();
    }

    /// <summary>
    /// At start: rejoins live tabs and restores known ended tabs for explicit restart, regardless of orchestra.
    /// Matches stable identity (old metadata: main-tab name and directory). Never starts anything by itself.
    /// </summary>
    public void FindRunningTabs()
    {
        var statusRevision = StatusRevision;
        var distro = _cfg.WslDistro;
        Task.Run(() => TabSession.FindRunning(TabSession.DefaultRoot, TabSession.Liveness(distro), includeEnded: true)).ContinueWith(t =>
        {
            if (_disposed || !t.IsCompletedSuccessfully || t.Result.Count == 0) return;
            if (ProbeWsl == WslHealth.Check) _ = CheckOldWslTabs(distro, t.Result);
            var joined = RestoreTabs(t.Result);
            if (joined.Count == 0) return;
            StartPolling();
            TabsChanged();
            ShowRecoveredStatus(joined, statusRevision);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    internal List<TabViewModel> RestoreTabs(IReadOnlyList<TabSession.RunningTab> foundTabs)
    {
        var sessions = new Dictionary<string, TabSession>();
        var joined = new List<TabViewModel>();
        foreach (var found in foundTabs)
        {
            if (Match(found.Tab) is not { } row) continue;
            if (!found.ShellAlive)
            {
                row.LaunchedAs = found.Tab;
                row.SetState(found.Log.Exited ? TabState.Closed : TabState.Lost, found.Log.CliExit);
                joined.Add(row);
                continue;
            }
            try
            {
                if (!sessions.TryGetValue(found.SessionDirectory, out var session))
                    sessions[found.SessionDirectory] = session = TabSession.Open(found.SessionDirectory);
                // The newest session is first: new tabs and reopened ones join its window.
                _session ??= session;
                row.LaunchedAs = found.Tab;
                row.Session = session;
                row.Track = session.Track(found.Id);
                row.ShellPid = found.Log.Pid;
                row.LaunchedAt = DateTime.UtcNow - TabStatus.StartTimeout;
                row.RaiseRestartTip();
                row.SetState(TabStatus.Evaluate(found.Log, TabStatus.StartTimeout, null), found.Log.CliExit, null,
                    session.ReadActivity(found.Id, found.Log, DateTime.UtcNow), found.Log.WatchingSince);
                joined.Add(row);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // The ghost window (#393) hides the rejoined windows now, not at the first status poll (#384).
        if (joined.Any(r => r.Session is not null)) KeepTerminalsHidden();
        return joined;
    }

    /// <summary>Stable identity survives renames and equal folders/names. Old session metadata falls back to the original project row.</summary>
    internal TabViewModel? Match(TabConfig running) =>
        Tabs.FirstOrDefault(t => t.LaunchedAs is null && (string.IsNullOrWhiteSpace(running.Id)
            ? t.IsProject && t.Name.Trim() == running.Name.Trim() && t.Directory.Trim() == running.Directory.Trim()
            : t.Id == running.Id));

    /// <summary>Reads the logs and checks liveness off the UI thread (UNC reads can take a few hundred ms).</summary>
    /// <summary>The last status poll, continuation included; tests wait for it.</summary>
    internal Task PollTask { get; private set; } = Task.CompletedTask;
    internal event Action<DateTime>? ResourceHistoryTick;

    internal void Poll()
    {
        if (_disposed || MaintenanceRestart.IsBusy) return;
        var watched = Tabs.Where(t => t.TrackId is not null && t.Session is not null)
            .Select(t => (Row: t, Id: t.TrackId!, t.LaunchedAt, Session: t.Session!, Name: t.Name, Windowless: t.Track?.Headless == true)).ToList();
        if (watched.Count == 0) foreach (var tab in Tabs) tab.SetFocused(false);
        EndLostBoosts();
        if (watched.Count > 0) CheckRuntimeHealth();
        if (MaintenanceRestart.IsBusy) return;
        if (_polling || watched.Count == 0)
        {
            ResourceHistoryTick?.Invoke(DateTime.UtcNow);
            return;
        }
        _polling = true;
        var generation = _pollGeneration;
        _pollStarted = PollClock();
        _pollDistro = _cfg.WslDistro;
        EnsureLogWatchers(watched.Select(w => w.Session).Distinct());
        var focusRevision = FocusRevision;
        // A renamed tab's shell sets the new name from now on (#281); written once per name, not every poll.
        var renamed = watched.Where(w => w.Row.TitleWritten != w.Name).Select(w => (w.Session, w.Id, w.Name)).ToList();
        foreach (var w in watched) w.Row.TitleWritten = w.Name;
        var distro = _cfg.WslDistro;
        var settingsPath = AgySettingsFile;
        var previousProcs = _procs;
        var previousGpu = _gpu;
        var channelOn = _cfg.TabStatusChannel;
        var procRoot = PollProcRoot ?? ProcSnapshot.Root(distro);
        var procFiles = PollProcFiles;
        PollTask = Task.Run(() =>
        {
            foreach (var (session, id, name) in renamed) session.WriteTitle(id, name);
            // A session window closed as a whole (#283): its tabs count as closed, however alive their shells still look.
            TerminalHider.Keep(watched.Select(w => w.Session.WindowName)); // a launch may have opened or shown a window (#368)
            var closedWindows = TerminalWindows.Closed(watched.Select(w => w.Session.WindowName)).ToHashSet(StringComparer.Ordinal);
            var logs = watched.Select(w => w.Session.ReadLog(w.Id)).ToList();
            // CPU activity (#215): one /proc scan for all running tabs, compared with the previous poll's. It reads only the trees of the
            // shells whose liveness the poll judges where that is cheaper (#683), and is taken when one of them can be running (its CLI
            // has not exited); the liveness check answers from it.
            var measuredAt = DateTime.UtcNow;
            var shells = logs.Where(l => l is { Pid: not null, Exited: false }).Select(l => l!.Pid!.Value).Distinct().ToList();
            var scan = logs.Any(l => l is { Pid: not null, Exited: false, CliExit: null }) ? ProcSnapshot.ReadTrees(procRoot, shells, previousProcs, procFiles) : null;
            var live = PollLiveness(scan, procRoot, procFiles);
            var results = watched.Zip(logs).Select(pair =>
            {
                var (w, log) = pair;
                var denied = log?.Denied?.SelectMany(AgyPermissions.Programs).Distinct().ToList();
                var now = DateTime.UtcNow;
                var state = TabStatus.Evaluate(log, now - w.LaunchedAt, live);
                var windowClosed = !w.Windowless && closedWindows.Contains(w.Session.WindowName);
                return (w.Row, w.Id, State: state, WindowClosed: windowClosed, log?.CliExit, Denied: denied,
                    log?.Pid, Activity: w.Session.ReadActivity(w.Id, log, now), log?.WatchingSince, Log: log, LastOutput: w.Session.LastOutput(w.Id));
            }).ToList();
            // Only titles that are due (#492): each restore starts a process, so unchanged tabs are refreshed every 45 s, not every poll.
            var titles = _titleRefresher.Due(results.Zip(watched)
                .Where(pair => !pair.Second.Windowless && pair.First.Log is { Pid: > 0, StartTime: > 0, Exited: false }
                    && pair.First.State is not (TabState.Lost or TabState.Closed or TabState.NotStarted))
                .Select(pair => (new TabTitles.Target(pair.First.Log!.Pid!.Value, pair.First.Log.StartTime!.Value, pair.Second.Name),
                    pair.Second.Session.Directory + "|" + pair.Second.Id, pair.First.Log.CliGeneration)).ToList(), TitleClock());
            if (titles.Count > 0) TabTitles.Restore(titles, distro);
            // agy's settings are only read while a tab has a denial to offer rules for.
            var settings = results.Any(r => r.State == TabState.Denied) ? ReadText(settingsPath) : null;
            var procs = results.Any(r => r.State == TabState.Running) ? scan : null;
            // GPU (#335): in the same poll, over the same running tabs' process trees; null where no GPU measure exists.
            var gpu = procs is null ? null : TabGpu.ScanForPoll(procRoot, procs,
                results.Where(r => r is { State: TabState.Running, Log.Pid: not null }).Select(r => r.Log!.Pid!.Value), previousGpu);
            var cpu = results.Select(r => procs is not null && r is { State: TabState.Running, Log.Pid: { } shell }
                && TabCpu.Measure(previousProcs, procs, shell, r.Log.StartTime) is { } sample
                ? sample with { Gpu = TabGpu.Measure(previousGpu, gpu, procs, shell) } : null).ToList();
            // The status channel (#249): what each tab's agent reported; nothing is read while the setting is off.
            var channels = watched.Select(w => channelOn ? w.Session.ReadChannel(w.Id) : TabChannelState.Empty).ToList();
            var starts = new Dictionary<int, long?>();
            if (live is not null) foreach (var r in results) if (r.Log?.Pid is { } shell) starts[shell] = live(shell);
            var liveness = new PolledLiveness(distro, live is not null, starts);
            return (results, settings, measuredAt, procs, gpu, cpu, channels, liveness);
        }).ContinueWith(t =>
        {
            using var uiActivity = UiActivity.Enter("status-poll-apply");
            if (generation != _pollGeneration) return;
            _polling = false;
            if (_disposed) return;
            var pollNow = DateTime.UtcNow;
            if (!t.IsCompletedSuccessfully)
            {
                ResourceHistoryTick?.Invoke(pollNow);
                return;
            }
            var (results, settings, measuredAt, procs, gpu, cpu, channels, liveness) = t.Result;
            _polledLiveness = liveness;
            UpdateMachineLoad(_procs, procs);
            _procs = procs;
            _gpu = gpu;
            // The archive uses the counter's whole-WSL value. The status indicator still uses its tab-device heuristic.
            var wholeWsl = gpu?.WslShare is { } share ? new GpuReading(share, true) : null;
            var anyActivityChanged = false;
            UpdateTabPeers();
            var focus = new List<(TabViewModel, TabState, TabLog?)>();
            for (var i = 0; i < results.Count; i++)
            {
                var (row, id, polled, windowClosed, rc, denied, pid, hookActivity, watchingSince, log, lastOutput) = results[i];
                var channel = channels[i];
                // Track IDs are local to a session. Ignore a result for the former shell after a relaunch.
                if (MaintenanceRestart.IsBusy || row.TrackId != id || row.Session != watched[i].Session) continue;
                if (windowClosed) row.WindowClosed = true;
                var state = row.WindowClosed && polled is TabState.Starting or TabState.Running or TabState.CliExited or TabState.CliMissing
                    ? TabState.Closed : polled;
                var sample = state == TabState.Running ? cpu[i] : null;
                var refinedActivity = TabStatus.ApplyChannelIdle(hookActivity, log, lastOutput, pollNow, channel);
                var activity = TabCpu.Combine(refinedActivity, row.ApplyResourcePoll(sample, wholeWsl, measuredAt, pollNow));
                var previousActivity = row.Activity;
                row.ShellPid = pid;
                UpdateApproval(row, id, state, log);
                RestartWhenIdle(row, state, activity, log);
                AdvanceRestart(row, state, log, pollNow);
                ClearRowError(row, state, log);
                var changed = row.SetState(state, rc, denied, activity, activity == Activity.Watching ? watchingSince : null, AutoClear.ClearedAt(log));
                if (changed || row.Activity != previousActivity) anyActivityChanged = true;
                UpdateBoost(row, state, log, procs, pollNow);
                row.RefreshInputState(log, lastOutput);
                RequestAutoClear(row, id, state, log, lastOutput);
                NoticeIdle(row, state, activity, channel, Clock());
                SendContextWhenIdle(row, state, activity, log);
                focus.Add((row, state, log));
                if (!changed) continue;
                if (TabStatus.IsUnexpected(state, rc))
                {
                    if (AllowInfoNotification())
                    {
                        if (_cfg.Notifications) Notifier.Show("BoosterAI", Loc.Format("notify.body", row.Name, row.StatusText));
                        PlaySound(SoundEffect.Finished);
                    }
                }
            }
            foreach (var (watch, channel) in watched.Zip(channels))
                if (watch.Row.TrackId == watch.Id && watch.Row.Session == watch.Session) UpdateChannel(watch.Row, channel);
            CheckContactNotices();
            UpdateUsageReports(results.Zip(watched).Where(p => p.First.Row.TrackId == p.First.Id && p.First.Row.Session == p.Second.Session).Select(p => (p.First.Row, p.First.Log)));
            // The active tab and the typing indicator (#302, TabFocus).
            UpdateFocus(focus, newerFastReading: focusRevision != FocusRevision);
            if (anyActivityChanged) _ = RefreshAccountLimitsAsync();
            // A tab that closed can be started again: the Start button counts it. An idle poll changes none of it (#498).
            TabsChangedIfNeeded();
            // AI monitoring (#666): a run when one is due; nothing while it is off.
            MonitorTick();
            OfferRules(settings);
            ResourceHistoryTick?.Invoke(pollNow);
        }, SynchronizationContext.Current is not null ? TaskScheduler.FromCurrentSynchronizationContext() : TaskScheduler.Default);
    }

    /// <summary>Queues one prompt to the existing PTY; it never calls Start, Restart or process-control methods.</summary>
    public bool ReloadOrchestra(TabViewModel row)
    {
        using var uiActivity = UiActivity.Enter("orchestra-reload");
        if (!row.CanReloadOrchestra || row.Session is not { } session || row.TrackId is not { } id) return false;
        try
        {
            var log = session.ReadLog(id);
            var live = log is null ? null : UiLiveness(log.Pid);
            if (log is null || live is null || !TabSession.IsAlive(log, live)) return false;
            var due = OrchestraReload.Due(row.LaunchedAs, TabStatus.Evaluate(log, DateTime.UtcNow - row.LaunchedAt, live),
                TabCpu.Combine(session.ReadActivity(id, log, DateTime.UtcNow), row.Cpu.Active), row.PendingRestart, IsClosingAll || row.IsClosing,
                log, session.LastOutput(id), row.OrchestraRequestedFor, DateTime.UtcNow);
            if (due is null || !session.TryRequestInput(id, due.Value.Since, OrchestraReload.Command, log, "orkester")) return false;
            row.OrchestraRequestedFor = due.Value.IdleAt;
            row.RaiseRestartTip();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Where a context command's keys go (#398): the tab's mirror channel (tabN.term), as the terminal view's own keys. Null: the tab has
    /// no mirror now. Tests replace it.
    /// </summary>
    internal Func<TabViewModel, Action<string>?> ContextKeys { get; set; } = row =>
        row.Session is { } session && row.TrackId is { } id && session.Mirror(id) is { } mirror && mirror.BindInputToCurrentStream()
            ? text => mirror.SendText(text) : null;

    /// <summary>The pauses of a context command (Enter after the text, the wait after Esc); tests make them immediate.</summary>
    internal Func<TimeSpan, Task> ContextDelay { get; set; } = Task.Delay;

    /// <summary>
    /// The terminal view's Rensa and Sammanfatta (#390, #398): types the command of <paramref name="kind"/> (ContextCommand) into the
    /// tab's CLI through its mirror, when the tab's current log still says it can be typed at all. <paramref name="interrupt"/> ("Nu"):
    /// sends the agent's interrupt key first. A command waiting for the tab is replaced. False: nothing was sent.
    /// </summary>
    internal bool SendContextCommand(TabViewModel row, string kind, bool interrupt)
    {
        using var uiActivity = UiActivity.Enter("context-command");
        if (row.Session is not { } session || row.TrackId is not { } id) return false;
        try
        {
            var log = session.ReadLog(id);
            var live = log is null ? null : UiLiveness(log.Pid);
            if (log is null || live is null || !TabSession.IsAlive(log, live)) return false;
            var state = TabStatus.Evaluate(log, DateTime.UtcNow - row.LaunchedAt, live);
            if (ContextCommand.Check(row.LaunchedAs, state, IsClosingAll || row.IsClosing || row.Restarting, log) != ContextCommand.Block.None) return false;
            var agent = ContextCommand.AgentOf(row.LaunchedAs?.Llm, log.InterpreterGeneration);
            if (agent?.Command(kind) is not { } command) return false;
            if (ContextKeys(row) is not { } keys) return false;
            row.PendingContext = null;
            var idleBefore = log.IdleAt;
            var cliStart = log.CliStartAt;
            void SendWhileCurrent(string text)
            {
                if (row.Session != session || row.TrackId != id || IsClosingAll || row.IsClosing || row.Restarting) return;
                try
                {
                    if (session.ReadLog(id) is { MirrorProtocol: TabMirror.Protocol, CliExit: null, Exited: false } current
                        && current.CliStartAt == cliStart) keys(text);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            // End the wait early if the log shows the turn ended after the interrupt.
            bool Idle() => session.ReadLog(id) is { Activity: Activity.Idle, IdleAt: { } idle } && idle != idleBefore;
            _ = ContextCommand.Type(SendWhileCurrent, command, interrupt, ContextDelay, Idle, agent);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// "Vänta tills ledig" (#398): a context command waiting for its tab is typed exactly once when the poll finds the tab idle as its
    /// row shows it (<see cref="ContextCommand.IsIdle"/>, as <see cref="RestartWhenIdle"/>). It is dropped, unsent, when the tab's CLI
    /// is no longer the one it was queued for (a restart, in place or not), the tab closes, or the command can no longer be typed.
    /// </summary>
    internal void SendContextWhenIdle(TabViewModel row, TabState state, Activity activity, TabLog? log)
    {
        if (row.PendingContext is not { } pending) return;
        if (row.TrackId != pending.TrackId || log?.CliStartAt != pending.CliStartAt
            || ContextCommand.Check(row.LaunchedAs, state, IsClosingAll || row.IsClosing || row.Restarting, log) != ContextCommand.Block.None)
        {
            row.PendingContext = null;
            return;
        }
        if (!ContextCommand.IsIdle(state, activity, log?.ApprovalAt is not null, row.PendingRestart)) return;
        row.PendingContext = null;
        SendContextCommand(row, pending.Kind, interrupt: false);
    }

    /// <summary>
    /// Types /clear into a tab whose claude has been idle for the configured time (AutoClear.Due), once per idle period.
    /// The tab's bs_pty picks the request up within a second and logs whether it typed it; the status then says so.
    /// </summary>
    private void RequestAutoClear(TabViewModel row, string id, TabState state, TabLog? log, DateTime? lastOutput)
    {
        if (row.Session is not { } session || row.OrchestraRequestedFor == log?.IdleAt && log?.IdleAt is not null) return;
        if (AutoClear.Due(_cfg.AutoClearIdle, _cfg.AutoClearMinutes, row.LaunchedAs, state, row.Activity, row.PendingRestart,
                IsClosingAll || row.IsClosing, log, lastOutput, row.AutoClearRequestedFor, DateTime.UtcNow, row.Cpu.ActiveAt) is not { } due) return;
        // Asked once per idle period even when the write fails: a tab that cannot take it is not asked every poll.
        row.AutoClearRequestedFor = due.IdleAt;
        try
        {
            if (log is { InputProtocol: >= 2 }) session.TryRequestInput(id, due.Since, AutoClear.Command, log, "clear");
            else session.RequestInput(id, due.Since, AutoClear.Command);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>agy's settings.json as this process can read it; null until the WSL home is known.</summary>
    private string? AgySettingsFile => PathMapping.ToLocalPath(AgyPermissions.SettingsPath, _cfg.WslDistro, _wslHome);

    private static string? ReadText(string? path)
    {
        try { return path is not null && File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private readonly HashSet<string> _dismissedPrograms = [];

    /// <summary>The denied tabs and the programs agy's settings do not allow yet (minus those dismissed this session).</summary>
    private List<(TabViewModel Row, IReadOnlyList<string> Missing)> DeniedRows(string? settings) =>
        Tabs.Where(t => t.DeniedPrograms.Count > 0 && t.LaunchedAs?.Llm == "agy")
            .Select(t => (Row: t, Missing: AgyPermissions.Missing(settings, t.DeniedPrograms.Except(_dismissedPrograms))))
            .Where(r => r.Missing.Count > 0).ToList();

    private void OfferRules(string? settings)
    {
        var rows = DeniedRows(settings);
        if (rows.Count == 0) { Denial.Hide(); return; }
        Denial.Offer(rows.SelectMany(r => r.Missing).Distinct().ToList(), rows.Select(r => r.Row.Name.Trim()).ToList());
    }

    /// <summary>Adds allow-rules for the offered programs to agy's settings and runs the denied tabs again.</summary>
    public void AllowDenied()
    {
        if (AgySettingsFile is not { } path) { ShowError(ErrorKind.WslHome, Loc.Get("status.wslHomeMissing"), AllowDenied); return; }
        try
        {
            var current = File.Exists(path) ? File.ReadAllText(path) : null;
            var rows = DeniedRows(current);
            var programs = rows.SelectMany(r => r.Missing).Distinct().ToList();
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Written in place, so the file keeps its permissions (agy creates it 0600).
            File.WriteAllText(path, AgyPermissions.AddRules(current, programs));
            Denial.Hide();
            ShowStatus(Loc.Format("status.rulesAdded", string.Join(", ", programs)));
            var closed = new List<(TabViewModel Row, TabConfig Tab)>();
            foreach (var (row, _) in rows)
                if (row.LaunchedAs is { } launched && !RestartExited(row, launched, resume: false)) closed.Add((row, launched));
            RestartClosed(closed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ShowError(ErrorKind.Rules, Loc.Format("status.rulesFailed", path, e.Message), AllowDenied);
        }
    }

    /// <summary>"Not now": the offered programs are not offered again until BoosterAI restarts.</summary>
    public void DismissDenied()
    {
        _dismissedPrograms.UnionWith(Denial.Programs);
        Denial.Hide();
    }

    /// <summary>Shows the tab's directory in Explorer, Finder or the Linux file manager.</summary>
    public void OpenFolder(TabViewModel tab)
    {
        var local = PathMapping.ToLocalPath(tab.Directory, _cfg.WslDistro, _wslHome);
        if (local is null) { ShowError(ErrorKind.WslHome, Loc.Get("status.wslHomeMissing"), () => OpenFolder(tab)); return; }
        if (!System.IO.Directory.Exists(local)) { ShowError(ErrorKind.Folder, Loc.Format("status.dirMissing", tab.Directory)); return; }
        try
        {
            var opener = OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open";
            var psi = new ProcessStartInfo(opener) { UseShellExecute = false };
            psi.ArgumentList.Add(local);
            Process.Start(psi);
        }
        catch (Exception e)
        {
            ShowError(ErrorKind.Folder, Loc.Format("status.openFailed", e.Message));
        }
    }

    /// <summary>Opens one tab whose AI is asked to install the orchestra in that project.</summary>
    public void InstallOrkester(TabViewModel tab)
    {
        var cfg = new AppConfig
        {
            WslDistro = _cfg.WslDistro, LinuxTerminal = _cfg.LinuxTerminal, ZoomPercent = _cfg.ZoomPercent,
            Tabs = [tab.ToConfig(forLaunch: false)],
        };
        cfg.Tabs[0].Enabled = true;
        cfg.Tabs[0].Name = tab.Name.Trim() + " (" + Loc.Get("tab.installSuffix") + ")";
        if (cfg.Tabs[0].Llm == "claude") cfg.Tabs[0].Advisor = ClaudeAdvisor; // #303: every Claude tab
        // Tracked like a started tab (not monitored), so its agent gets the same --settings, e.g. agy's quota status line (#212).
        TabTrack? track = null;
        try
        {
            _session ??= new TabSession(TabSession.DefaultRoot, DateTime.Now, TabSession.Liveness(_cfg.WslDistro));
            track = _session.NewTrack(_cfg.AutoUpdateClis, logo: _cfg.ShowTabLogo);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* untracked: the plain command */ }
        var error = Launcher.Launch(cfg, Launcher.InstallOrkesterPrompt, _ => track);
        // The files appear once the agent has worked; reopening BoosterAI or editing the path rechecks.
        ShowLaunchOutcome(error, cfg.Tabs, () => InstallOrkester(tab), Loc.Format("status.installRunning", tab.Name.Trim()));
        if (error != "")
        {
            if (_cfg.Notifications && AllowInfoNotification()) Notifier.Show("BoosterAI", error);
            if (AllowInfoNotification()) PlaySound(SoundEffect.Error);
        }
    }
}

/// <summary>The quiet bar offering allow-rules for commands agy denied (see MainViewModel.AllowDenied).</summary>
public sealed class DenialViewModel : Observable
{
    private bool _visible;
    private string _text = "";

    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    public string Text { get => _text; private set => Set(ref _text, value); }
    public IReadOnlyList<string> Programs { get; private set; } = [];
    public string AllowTip => Loc.Format("denied.allow.tip", AgyPermissions.SettingsPath,
        string.Join(", ", Programs.Select(p => $"command({p})")));

    public void Offer(IReadOnlyList<string> programs, IReadOnlyList<string> tabs)
    {
        Programs = programs;
        Text = Loc.Format("denied.offer", string.Join(", ", programs), string.Join(", ", tabs));
        Raise(nameof(AllowTip));
        IsVisible = true;
    }

    public void Hide() => IsVisible = false;
}

/// <summary>One entry of the language picker: "auto", "sv" or "en".</summary>
public sealed record LanguageChoice(string Id)
{
    public string Label => Loc.Get("language." + Id);
}

/// <summary>One entry of the appearance picker: "auto", "light" or "dark".</summary>
public sealed record ThemeChoice(string Id)
{
    public string Label => Loc.Get("theme." + Id);
}

/// <summary>One entry of the context handover picker (#375): "ask", "always" or "never".</summary>
public sealed record HandoffChoice(string Id)
{
    public string Label => Loc.Get("handoff.mode." + Id);
}

/// <summary>One entry of the close button picker (#657): "exit", "minimize" or "tray".</summary>
public sealed record CloseButtonChoice(string Id)
{
    public string Label => Loc.Get("closeButton." + Id);
}

/// <summary>One entry of the "After Start" picker: "keep", "minimize" or "close".</summary>
public sealed record AfterLaunchChoice(string Id)
{
    public string Label => Loc.Get("afterLaunch." + Id);
}

/// <summary>One entry of the zoom picker; 0 means the terminal's default size.</summary>
public sealed record ZoomChoice(int Percent)
{
    public string Label => Percent == 0 ? Loc.Get("zoom.default") : Loc.Format("zoom.percent", Percent);
}

/// <summary>
/// The discreet "Version X finns" bar in the main window: a background check at start, when the window is
/// activated and every Interval while it stays active, and the verified self-update (only for a copy in the
/// tools/install-* location).
/// </summary>
/// <summary>The side effects of a self-update (#331), behind a seam so tests never download, write next to the real
/// config or start a helper.</summary>
public interface IUpdateSteps
{
    /// <summary>Whether this process is the installed copy that may replace itself.</summary>
    bool IsInstalledCopy { get; }
    /// <summary>Where the post-restart marker lives (next to config.json).</summary>
    string MarkerFile { get; }
    /// <summary>Downloads, verifies and extracts the new executable, reporting progress.</summary>
    Task StageAsync(ReleaseInfo release, ReleaseAsset asset, IProgress<UpdateProgress> progress);
    /// <summary>Starts the helper that swaps the executable once this process exits; throws when it cannot start.</summary>
    void Launch(ReleaseInfo release);
}

/// <summary>The real steps: GitHub download into %TEMP%, staging next to the installed executable (on macOS next to the
/// BoosterAI.app bundle the process runs from, #634), the helper script.</summary>
public sealed class AppUpdateSteps(bool windows, bool macOS = false) : IUpdateSteps
{
    private UpdateClient? _client;

    public static string InstalledPath(bool windows) => UpdateLogic.InstallPath(windows,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>What an update replaces: the installed executable, or on macOS the running BoosterAI.app (null outside one).</summary>
    public static string? TargetPath(bool windows, bool macOS) =>
        macOS ? UpdateLogic.MacAppBundle(Environment.ProcessPath) : InstalledPath(windows);

    public bool IsInstalledCopy => macOS ? TargetPath(windows, macOS) is not null
        : UpdateLogic.IsInstalledCopy(Environment.ProcessPath, windows,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public string MarkerFile => ConfigStore.FileNextToConfig(UpdateMarker.FileName);

    private static string WorkDir(ReleaseInfo release) => Path.Combine(Path.GetTempPath(), "BoosterAI-update-" + release.Version);

    private string Target => TargetPath(windows, macOS) ?? throw new UpdateException(Loc.Get("update.error.noBundle"));

    public Task StageAsync(ReleaseInfo release, ReleaseAsset asset, IProgress<UpdateProgress> progress)
    {
        _client ??= new UpdateClient(UpdateClient.CreateHttp());
        return _client.StageAsync(release, asset, windows, WorkDir(release), Target + ".new", progress);
    }

    public void Launch(ReleaseInfo release)
    {
        var target = Target;
        UpdateClient.LaunchHelper(windows, Environment.ProcessId, target, target + ".new", WorkDir(release),
            ConfigStore.FileNextToConfig("update.log"), macOS: macOS);
    }
}

/// <summary>What the update bar shows (#331): the offer, the three install phases, a failure, or the result of a restart.</summary>
public enum UpdateBarPhase { Offer, Downloading, Installing, Restarting, Failed, Updated, NotApplied }

public sealed class UpdateViewModel : Observable
{
    private readonly AppConfig _cfg;
    private readonly Action _save;
    private readonly bool _windows = OperatingSystem.IsWindows();
    private readonly IUpdateSteps _steps;
    private UpdateClient? _client;
    private DispatcherTimer? _timer;
    /// <summary>
    /// The platform the bar offers a release for: this machine's. The test assembly pins it to x64 without macOS, so the
    /// update tests behave alike on every runner, including Apple Silicon (#618).
    /// </summary>
    internal static (bool MacOS, Architecture Arch) Platform { get; set; } = (OperatingSystem.IsMacOS(), RuntimeInformation.OSArchitecture);
    /// <summary>macOS (#618) offers its own .app zip; a copy that cannot replace itself (outside a .app bundle, or
    /// translocated by Gatekeeper) names that zip. Tests set it to check that on Linux.</summary>
    internal bool MacOS { get; set; } = Platform.MacOS;
    private ReleaseInfo? _release;
    private ReleaseAsset? _asset;
    private AppVersion? _laterVersion;
    private DateTime? _laterUtc;
    private bool _active;
    private bool _visible, _checking, _preparing, _canInstall, _stalled;
    private UpdateBarPhase _phase = UpdateBarPhase.Offer;
    private string _text = "", _progressText = "";
    private double? _percent;

    public UpdateViewModel(AppConfig cfg, Action save, IUpdateSteps? steps = null)
    {
        _cfg = cfg;
        _save = save;
        _steps = steps ?? new AppUpdateSteps(_windows, Platform.MacOS);
    }

    /// <summary>How progress reports reach the view model; by default posted to the UI thread that clicked Update. Tests apply them inline.</summary>
    internal Action<Action>? Marshal { get; set; }

    /// <summary>How long "Updated to version x" stays after a successful update's restart.</summary>
    internal TimeSpan ConfirmationTime { get; set; } = TimeSpan.FromSeconds(8);

    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    public string Text { get => _text; private set => Set(ref _text, value); }
    public UpdateBarPhase Phase => _phase;
    /// <summary>Preparing, downloading, installing or restarting: no buttons, a progress bar.</summary>
    public bool IsBusy => _preparing || _phase is UpdateBarPhase.Downloading or UpdateBarPhase.Installing or UpdateBarPhase.Restarting;
    /// <summary>Whether this copy can replace itself; otherwise the bar links to the releases page.</summary>
    public bool CanInstall { get => _canInstall; private set { if (Set(ref _canInstall, value)) RaiseButtons(); } }
    /// <summary>An update failed here, or the restart did not bring the new version: the text is shown in the danger colour.</summary>
    public bool Failed => _phase is UpdateBarPhase.Failed or UpdateBarPhase.NotApplied;
    public bool IsUpdated => _phase == UpdateBarPhase.Updated;
    public bool ShowOfferIcon => !IsUpdated;
    public bool ShowInstall => !IsBusy && CanInstall && _phase == UpdateBarPhase.Offer;
    /// <summary>"Try again" after a failure, or after a restart that kept the old version once the release is known again.</summary>
    public bool ShowRetry => !IsBusy && CanInstall && Failed && _release is not null;
    public bool ShowPage => (!CanInstall || Failed) && !IsBusy && !IsUpdated;
    public bool ShowDismiss => !IsBusy && !IsUpdated && _release is not null;
    /// <summary>A close button for the notices that have no release to dismiss.</summary>
    public bool ShowClose => IsUpdated || (_phase == UpdateBarPhase.NotApplied && _release is null);
    public string PageUrl => _release?.PageUrl ?? UpdateLogic.ReleasesPage;
    /// <summary>The release's one-line summary in the app language; null (nothing shown) for releases without one.</summary>
    public string? Summary => _release?.SummaryFor(Loc.Language);
    public bool HasSummary => Summary is not null && _phase == UpdateBarPhase.Offer;
    /// <summary>"Show more" and the version link: the release page from the running version to the new release, or
    /// without one what is new in the running version since the version it was updated from.</summary>
    public string MoreUrl => UpdateLogic.MoreUrl(_release, UpdateLogic.Current, AppVersion.Parse(_cfg.UpdatedFromVersion), Loc.Language);
    /// <summary>The from/to that "Show more" and the version link open in the What's new view (#252); same rule as <see cref="MoreUrl"/>.</summary>
    public ReleaseRange MoreRange => UpdateLogic.MoreRange(_release, UpdateLogic.Current, AppVersion.Parse(_cfg.UpdatedFromVersion));
    /// <summary>The release the bar offers, if any: the view shows its summary when the release data does not have it yet.</summary>
    public ReleaseInfo? OfferedRelease => _release;
    public string InstallTip => Loc.Format("update.install.tip", _release?.Version.ToString() ?? "");

    /// <summary>The bar under the text: while downloading, installing and restarting.</summary>
    public bool ShowProgress => IsBusy;
    /// <summary>Indeterminate unless the download's size is known.</summary>
    public bool ProgressIndeterminate => _phase != UpdateBarPhase.Downloading || _percent is null;
    /// <summary>0–100 of a download of known size (the bar's value, also for screen readers).</summary>
    public double ProgressValue => _percent ?? 0;
    /// <summary>"26 % · 12,4 av 48,0 MB", or "12,4 MB nedladdat" without a Content-Length; empty outside the download.</summary>
    public string ProgressText { get => _progressText; private set { if (Set(ref _progressText, value)) Raise(nameof(HasProgressText)); } }
    public bool HasProgressText => ProgressText != "";
    /// <summary>Whether the download has waited <see cref="UpdateClient.StallAfter"/> for a byte.</summary>
    public bool IsStalled => _stalled;

    private void RaiseButtons()
    {
        foreach (var n in new[] { nameof(ShowInstall), nameof(ShowRetry), nameof(ShowPage), nameof(ShowDismiss), nameof(ShowClose),
                     nameof(HasSummary), nameof(IsBusy), nameof(Failed), nameof(IsUpdated), nameof(ShowOfferIcon), nameof(Phase),
                     nameof(ShowProgress), nameof(ProgressIndeterminate), nameof(ProgressValue) })
            Raise(n);
    }

    private void SetPhase(UpdateBarPhase phase)
    {
        if (_phase == phase) return;
        _phase = phase;
        if (phase != UpdateBarPhase.Downloading) { _percent = null; _stalled = false; ProgressText = ""; Raise(nameof(IsStalled)); }
        RaiseButtons();
    }

    private string? InstalledPath => AppUpdateSteps.TargetPath(_windows, MacOS);

    /// <summary>Called once the main window exists: says how a previous update went, tidies it, checks now and then each minute while the window is active.</summary>
    public void Start()
    {
        if (UpdateLogic.NoteRun(_cfg, UpdateLogic.Current)) { _save(); Raise(nameof(MoreUrl)); }
        try { ShowRestartResult(UpdateLogic.Current, DateTime.UtcNow); } catch (Exception) { /* the notice is a courtesy */ }
        if (_steps.IsInstalledCopy && InstalledPath is { } installed)
            foreach (var leftover in UpdateLogic.StagingPaths(installed))
                try { UpdateClient.DeleteTree(leftover); } catch (Exception) { /* still locked; the next start tries again */ }
        if (_cfg.CheckForUpdates) _ = CheckAsync();
        _timer = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) =>
        {
            if (_active) CheckIfDue();
        });
        _timer.Start();
    }

    /// <summary>
    /// Reads and removes the marker the update wrote before its restart (#331): when the running version is the
    /// target, "Updated to version x" shows for <see cref="ConfirmationTime"/>; when an older version runs, the bar
    /// says the update did not go through (and offers Try again once the check finds the release). A normal start,
    /// without a marker, shows nothing.
    /// </summary>
    internal RestartOutcome ShowRestartResult(AppVersion current, DateTime nowUtc)
    {
        var marker = UpdateMarker.Take(_steps.MarkerFile);
        var outcome = RestartCheck.Outcome(marker, current, nowUtc);
        if (outcome == RestartOutcome.Updated)
        {
            Text = Loc.Format("update.done", current);
            SetPhase(UpdateBarPhase.Updated);
            IsVisible = true;
            _ = HideConfirmationAsync();
        }
        else if (outcome == RestartOutcome.NotApplied)
        {
            Text = Loc.Format("update.notApplied", marker!.To, current);
            SetPhase(UpdateBarPhase.NotApplied);
            IsVisible = true;
        }
        return outcome;
    }

    private async Task HideConfirmationAsync()
    {
        await Task.Delay(ConfirmationTime);
        if (_phase == UpdateBarPhase.Updated) Close();
    }

    /// <summary>The close button of a notice: hides the bar, so the next check may offer a release again.</summary>
    public void Close()
    {
        if (IsBusy) return;
        IsVisible = false;
        SetPhase(UpdateBarPhase.Offer);
    }

    /// <summary>The main window gained (true) or lost focus: an inactive or minimized window never checks.</summary>
    public void WindowActive(bool active)
    {
        _active = active;
        if (active && _timer is not null) CheckIfDue();
    }

    private void CheckIfDue()
    {
        if (_cfg.CheckForUpdates && UpdateLogic.IsDue(_cfg.LastUpdateCheck, DateTime.UtcNow)) _ = CheckAsync();
    }

    /// <summary>The setting was toggled: turning it on checks if one is due; turning it off hides the bar.</summary>
    public void SettingChanged()
    {
        if (!_cfg.CheckForUpdates) { if (!IsBusy && !IsUpdated) IsVisible = false; return; }
        if (_timer is not null && UpdateLogic.IsDue(_cfg.LastUpdateCheck, DateTime.UtcNow)) _ = CheckAsync();
    }

    /// <summary>How the latest release is fetched; tests replace it, the default asks GitHub through <see cref="UpdateClient"/>.</summary>
    internal Func<CancellationToken, Task<ReleaseInfo?>>? LatestSource { get; set; }

    /// <summary>How long Install waits for its last check before it installs the offered release.</summary>
    internal TimeSpan LastCheckTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private Task<ReleaseInfo?> FetchLatestAsync(CancellationToken ct)
    {
        if (LatestSource is { } source) return source(ct);
        _client ??= new UpdateClient(UpdateClient.CreateHttp());
        var client = _client;
        return Task.Run(() => client.LatestAsync(ct));
    }

    /// <summary>Whether a check may run now: never while an update runs; while a plain offer shows it only looks for a newer release.</summary>
    private bool MayCheck =>
        !IsBusy && (!IsVisible || (_phase == UpdateBarPhase.Offer && _release is not null)
            // A restart that kept the old version may still learn the release, so Try again can show.
            || (_phase == UpdateBarPhase.NotApplied && _release is null));

    internal async Task CheckAsync()
    {
        if (_checking || !MayCheck) return;
        _checking = true;
        try
        {
            var latest = await FetchLatestAsync(CancellationToken.None);
            // A failed request is retried at the next tick or activation, not counted as a check.
            if (latest is null) return;
            _cfg.LastUpdateCheck = DateTime.UtcNow;
            _save();
            // The state may have moved on while the request ran: an update started, or the bar changed.
            if (!MayCheck) return;
            // A shown offer is only replaced by a newer release; the same or an older one changes nothing.
            if (IsVisible && _release is { } shown && latest.Version.CompareTo(shown.Version) <= 0) return;
            if (_cfg.CheckForUpdates && UpdateLogic.ShouldOffer(latest, UpdateLogic.Current, _cfg.SkippedVersion)
                && !UpdateLogic.IsSnoozed(latest.Version, _laterVersion, _laterUtc, DateTime.UtcNow))
                Offer(latest, _steps.IsInstalledCopy);
        }
        catch (Exception) { /* silent: the check never interrupts */ }
        finally { _checking = false; }
    }

    /// <summary>Shows <paramref name="release"/>; after a restart that kept the old version the notice stays, now with Try again.</summary>
    internal void Offer(ReleaseInfo release, bool installedCopy)
    {
        SetRelease(release, installedCopy);
        if (_phase != UpdateBarPhase.NotApplied)
        {
            SetPhase(UpdateBarPhase.Offer);
            Text = CanInstall ? Loc.Format("update.available", release.Version)
                : MacOS ? Loc.Format("update.manual.mac", release.Version, _asset?.Name ?? $"BoosterAI-{release.Version}-osx-arm64.zip")
                : Loc.Format("update.manual", release.Version);
        }
        RaiseButtons();
        IsVisible = true;
    }

    /// <summary>Makes <paramref name="release"/> the one Install, the summary, the link and Show more point at, without touching the phase.</summary>
    private void SetRelease(ReleaseInfo release, bool installedCopy)
    {
        _release = release;
        _asset = UpdateLogic.SelectAsset(release.Assets, release.Version, UpdateLogic.RuntimeId(_windows, Platform.Arch, MacOS));
        CanInstall = installedCopy && _asset is not null;
        Raise(nameof(PageUrl));
        Raise(nameof(InstallTip));
        Raise(nameof(Summary));
        Raise(nameof(MoreUrl));
        Raise(nameof(MoreRange));
        Raise(nameof(OfferedRelease));
    }

    /// <summary>
    /// The last quick check before Install downloads (#565): when GitHub has a newer installable release than the
    /// offered one, that one is installed instead. A failure or timeout keeps the offered release.
    /// </summary>
    private async Task RefreshBeforeInstallAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(LastCheckTimeout);
            var latest = await FetchLatestAsync(cts.Token);
            if (latest is null || _release is not { } shown || latest.Version.CompareTo(shown.Version) <= 0) return;
            if (!UpdateLogic.ShouldOffer(latest, UpdateLogic.Current, null)) return;
            var asset = UpdateLogic.SelectAsset(latest.Assets, latest.Version, UpdateLogic.RuntimeId(_windows, Platform.Arch, MacOS));
            if (asset is null) return;
            SetRelease(latest, _steps.IsInstalledCopy);
            if (_phase == UpdateBarPhase.Offer) Text = Loc.Format("update.available", latest.Version);
        }
        catch (Exception) { /* the offered release is installed as before */ }
    }

    private static ReleaseInfo FakeRelease(string version, bool plain)
    {
        var v = AppVersion.Parse(version) ?? new AppVersion(9, 9, 9, "");
        var rid = UpdateLogic.CurrentRuntimeId ?? "linux-x64";
        var name = $"BoosterAI-{v}-{rid}{(rid.StartsWith("win-") || rid.StartsWith("osx-") ? ".zip" : ".tar.gz")}";
        return new ReleaseInfo("v" + v, v, false, UpdateLogic.ReleasesPage, [new(name, ""), new(UpdateLogic.SumsName, "")],
            plain ? null : "Nya flikar behåller sitt namn och en omstartad CLI ritas om rätt.",
            plain ? null : "Tabs keep their names and a restarted CLI redraws correctly.");
    }

    /// <summary>For --screenshot --fake-update 0.3.0: shows the bar as an installed copy would, without any network;
    /// "manual:0.3.0" shows it as a copy that cannot update itself (releases link); "plain:" leaves out the sample summary.</summary>
    public void ShowFake(string version)
    {
        var manual = version.StartsWith("manual:", StringComparison.Ordinal);
        if (manual) version = version["manual:".Length..];
        var plain = version.StartsWith("plain:", StringComparison.Ordinal);
        if (plain) version = version["plain:".Length..];
        Offer(FakeRelease(version, plain), installedCopy: !manual);
    }

    /// <summary>
    /// For --screenshot --fake-update-phase (#331): the bar in one phase of an update to <paramref name="version"/> with
    /// invented numbers, through the same state changes as a real update; nothing is downloaded, written or started.
    /// downloading | unknown-size | stalled | installing | restarting | failed | network | done | not-applied.
    /// </summary>
    public void ShowFakePhase(string phase, string version)
    {
        var release = FakeRelease(version.Replace("manual:", "").Replace("plain:", ""), plain: false);
        const long received = 13_002_342, total = 50_331_648; // 12.4 of 48.0 MB
        if (phase is "done" or "not-applied")
        {
            _release = null;
            Text = phase == "done" ? Loc.Format("update.done", release.Version)
                : Loc.Format("update.notApplied", release.Version, UpdateLogic.Current);
            SetPhase(phase == "done" ? UpdateBarPhase.Updated : UpdateBarPhase.NotApplied);
            RaiseButtons();
            IsVisible = true;
            return;
        }
        Offer(release, installedCopy: true);
        if (phase is "failed" or "network")
        {
            BeginInstall(release);
            Fail(new UpdateException(phase == "failed" ? Loc.Format("update.error.checksum", release.Assets[0].Name)
                : Loc.Format("update.error.network", Loc.Get("update.error.timeout"))));
            return;
        }
        BeginInstall(release);
        switch (phase)
        {
            case "unknown-size": Apply(new UpdateProgress(UpdatePhase.Downloading, received, null, false)); break;
            case "stalled": Apply(new UpdateProgress(UpdatePhase.Downloading, received, total, true)); break;
            case "installing": Apply(new UpdateProgress(UpdatePhase.Installing, 0, null, false)); break;
            case "restarting": Restarting(release); break;
            default: Apply(new UpdateProgress(UpdatePhase.Downloading, received, total, false)); break;
        }
    }

    /// <summary>"Senare": this version stays hidden for UpdateLogic.Snooze (until the app restarts); a newer one shows at once.</summary>
    public void Later()
    {
        if (IsBusy) return;
        _laterVersion = _release?.Version;
        _laterUtc = DateTime.UtcNow;
        IsVisible = false;
        SetPhase(UpdateBarPhase.Offer);
    }

    /// <summary>"Hoppa över den här versionen": saved, never offered again (a newer one still is).</summary>
    public void Skip()
    {
        if (IsBusy || _release is null) return;
        _cfg.SkippedVersion = _release.Version.ToString();
        _save();
        IsVisible = false;
        SetPhase(UpdateBarPhase.Offer);
    }

    private void BeginInstall(ReleaseInfo release)
    {
        Text = Loc.Format("update.downloading", release.Version);
        SetPhase(UpdateBarPhase.Downloading);
        _percent = null;
        ProgressText = "";
        RaiseButtons();
    }

    /// <summary>One progress report from staging; ignored once the phase has moved on (a late report after a failure).</summary>
    internal void Apply(UpdateProgress p)
    {
        if (_release is not { } release || _phase is not (UpdateBarPhase.Downloading or UpdateBarPhase.Installing)) return;
        if (p.Phase == UpdatePhase.Installing)
        {
            Text = Loc.Format("update.installing", release.Version);
            SetPhase(UpdateBarPhase.Installing);
            return;
        }
        if (_phase != UpdateBarPhase.Downloading) return;
        _percent = p.Percent;
        ProgressText = p.Total is { } t
            ? Loc.Format("update.progress", Loc.Number(_percent ?? 0, "0"), UpdateClient.Size(p.Received), UpdateClient.Size(t))
            : Loc.Format("update.progress.unknown", UpdateClient.Size(p.Received));
        if (_stalled != p.Stalled)
        {
            _stalled = p.Stalled;
            Raise(nameof(IsStalled));
            Text = Loc.Format(p.Stalled ? "update.stalled" : "update.downloading", release.Version);
        }
        Raise(nameof(ProgressValue));
        Raise(nameof(ProgressIndeterminate));
    }

    private void Restarting(ReleaseInfo release)
    {
        Text = Loc.Format("update.restarting", release.Version);
        SetPhase(UpdateBarPhase.Restarting);
    }

    private void Fail(Exception e)
    {
        Text = Loc.Format("update.failed", e is UpdateException ? e.Message : e.GetType().Name + ": " + e.Message);
        SetPhase(UpdateBarPhase.Failed);
    }

    /// <summary>Another approved installation may temporarily prevent staging and restarting this app (#451).</summary>
    internal Func<bool> MayInstall { get; set; } = () => true;

    public Task<bool> InstallAsync() => InstallAsync(beforeLaunch: null);

    /// <summary>
    /// Update and Try again: downloads (with progress), verifies and stages the new version, writes the restart marker
    /// and starts the helper; true when the app should now exit. "Restarting …" stays until it does.
    /// </summary>
    internal async Task<bool> InstallAsync(Action? beforeLaunch)
    {
        if (!MayInstall() || IsBusy || !CanInstall || _release is null || _asset is null || !_steps.IsInstalledCopy) return false;
        _preparing = true;
        RaiseButtons();
        ReleaseInfo release;
        ReleaseAsset asset;
        try
        {
            await RefreshBeforeInstallAsync();
            if (!MayInstall() || !CanInstall || _release is not { } r || _asset is not { } a) return false;
            release = r;
            asset = a;
            BeginInstall(release);
        }
        finally
        {
            _preparing = false;
            RaiseButtons();
        }
        var ui = SynchronizationContext.Current;
        var marshal = Marshal ?? (ui is null ? a => a() : a => ui.Post(_ => a(), null));
        var progress = new CallbackProgress<UpdateProgress>(p => marshal(() => Apply(p)));
        string? marker = null;
        try
        {
            var steps = _steps;
            await Task.Run(() => steps.StageAsync(release, asset, progress));
            marker = steps.MarkerFile;
            new UpdateMarker(UpdateLogic.Current.ToString(), release.Version.ToString(), DateTime.UtcNow).Write(marker);
            beforeLaunch?.Invoke();
            steps.Launch(release);
            Restarting(release);
            return true;
        }
        catch (Exception e)
        {
            if (marker is not null) try { File.Delete(marker); } catch (Exception) { }
            Fail(e);
            return false;
        }
    }
}

/// <summary>An <see cref="IProgress{T}"/> that calls back on the reporting thread; the caller decides where to marshal.</summary>
internal sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>One folder in the "Hitta projekt" list; it starts unticked so nothing is imported unless chosen.</summary>
public sealed class ImportItem(FoundProject project, Action changed) : Observable
{
    private bool _selected;

    public FoundProject Project { get; } = project;
    public string Name => Project.Name;
    public string Path => Project.Path;
    public string Kind => Project switch { { Git: true, Ai: true } => "git · AI", { Git: true } => "git", _ => "AI" };
    /// <summary>"Saknar orkester", "Har orkester, version okänd" or "Har orkester, version 0.9.0".</summary>
    public string Orchestra => Project switch
    {
        { Orchestra: false } => Loc.Get("import.orchestra.none"),
        { OrchestraVersion: { } v } => Loc.Format("import.orchestra.version", v),
        _ => Loc.Get("import.orchestra.unknown"),
    };
    public bool HasOrchestra => Project.Orchestra;
    public bool Selected { get => _selected; set { if (Set(ref _selected, value)) changed(); } }
}

/// <summary>The "Hitta projekt" dialog: scans a folder in the background and lists the projects not added yet.</summary>
public sealed class ImportViewModel : Observable, IProjectList
{
    private readonly HashSet<string> _existing;
    private CancellationTokenSource? _scan;
    private string _root = "", _message = "";
    private bool _scanning, _messageIsError;

    /// <param name="existing">Local paths of the projects already added; they are left out of the list.</param>
    public ImportViewModel(IEnumerable<string> existing) =>
        _existing = [.. existing.Select(ProjectScanner.Key)];

    public ObservableCollection<ImportItem> Items { get; } = [];
    public string Root { get => _root; private set { if (Set(ref _root, value)) Raise(nameof(Hint)); } }
    public string Hint => Loc.Format("import.hint", Root);
    public string Message { get => _message; private set => Set(ref _message, value); }
    public bool MessageIsError { get => _messageIsError; private set => Set(ref _messageIsError, value); }
    public bool IsScanning { get => _scanning; private set => Set(ref _scanning, value); }
    public bool HasItems => Items.Count > 0;
    public int SelectedCount => Items.Count(i => i.Selected);
    public bool CanImport => SelectedCount > 0;
    public string ImportLabel => SelectedCount switch { 0 => Loc.Get("import.none"), var n => Loc.FormatCount("import", n) };
    public IReadOnlyList<FoundProject> Selected => [.. Items.Where(i => i.Selected).Select(i => i.Project)];

    /// <summary>The header check box: on when every row is ticked, mixed when some are; setting it ticks or clears all.</summary>
    public bool? AllSelected
    {
        get => Items.All(i => i.Selected) ? Items.Count > 0 : Items.Any(i => i.Selected) ? null : false;
        set { foreach (var i in Items) i.Selected = value ?? true; }
    }

    private void SelectionChanged()
    {
        Raise(nameof(SelectedCount));
        Raise(nameof(CanImport));
        Raise(nameof(ImportLabel));
        Raise(nameof(AllSelected));
    }

    public async Task ScanAsync(string root, bool includeRoot = true)
    {
        _scan?.Cancel();
        var cancel = (_scan = new CancellationTokenSource()).Token;
        Root = root;
        Show([]);
        MessageIsError = false;
        if (!Directory.Exists(root))
        {
            Message = Loc.Format("import.rootMissing", root);
            MessageIsError = true;
            IsScanning = false;
            return;
        }
        IsScanning = true;
        Message = Loc.Format("import.scanning", root);
        try
        {
            var found = await Task.Run(() => ProjectScanner.Scan(root, cancel: cancel, includeRoot: includeRoot), cancel);
            if (cancel.IsCancellationRequested) return;
            var fresh = found.Where(f => !_existing.Contains(ProjectScanner.Key(f.Path))).ToList();
            Show(fresh);
            Message = Loc.Format(found.Count == 0 ? "import.nothing" : "import.allAdded", root);
        }
        catch (OperationCanceledException) { /* a newer scan replaced this one */ }
        catch (Exception e) { Message = Loc.Format("import.failed", e.Message); MessageIsError = true; }
        finally { if (!cancel.IsCancellationRequested) IsScanning = false; }
    }

    public void Cancel() => _scan?.Cancel();

    /// <summary>For --screenshot --window import: a fixed list, no file system access.</summary>
    public void ShowSample(string root)
    {
        Root = root;
        var sep = System.IO.Path.DirectorySeparatorChar;
        Show([
            new(root + sep + "webshop", "webshop", Git: true, Ai: true, Orchestra: true, OrchestraVersion: "0.9.0"),
            new(root + sep + "recipes", "recipes", Git: true, Ai: false),
            new(root + sep + "notes" + sep + "research", "research", Git: false, Ai: true, Orchestra: true),
            new(root + sep + "work" + sep + "intranet", "intranet", Git: true, Ai: true, Orchestra: true, OrchestraVersion: "0.8.2"),
        ]);
    }

    private void Show(IReadOnlyList<FoundProject> projects)
    {
        Items.Clear();
        foreach (var p in projects) Items.Add(new ImportItem(p, SelectionChanged));
        Raise(nameof(HasItems));
        SelectionChanged();
    }
}

/// <summary>
/// One entry of a tab's Agent box (#194): an agent and one of its accounts (<paramref name="AccountId"/> "" is the default
/// account). <paramref name="ShowAccount"/> is true for every entry of an agent with accounts besides its default one, which then
/// shows <paramref name="AccountName"/> as a label after the agent; <paramref name="Tip"/> describes that account.
/// <paramref name="Limit"/> is the account's plan-limit indicator (#200), null when unknown; the closed box shows it as a meter (#202).
/// <paramref name="Note"/> is the list's "Okänd"/"Troligen återställd" with its reason when a limit-capable entry has no known level (#214).
/// </summary>
public sealed partial record AgentChoice(string Llm, string AccountId, string AccountName, bool ShowAccount, string? Tip, LimitIndicator? Limit = null, LimitNote? Note = null)
{
    public bool HasLimit => Limit is not null;
    /// <summary>The reading's time beside an old level in the list (#214), "i går 18:10"; empty for a recent one.</summary>
    public string LimitStale => Limit?.Stale ?? "";
    public bool HasLimitStale => LimitStale.Length > 0;
    public bool HasLimitNote => Limit is null && Note is not null;
    public string LimitNoteCaption => Note?.Caption ?? "";
    public string? LimitNoteTip => Note?.Tip;
    public string LimitNoteName => Note?.Name ?? "";
    public bool LimitWarn => Limit?.Warn == true;
    public bool LimitCalm => Limit is { Warn: false };
    /// <summary>A used-up window on an account with credits (#293): the calmer credits style instead of the warning.</summary>
    public bool LimitCredits => Limit?.UsingCredits == true;
    public string LimitCaption => Limit?.Caption ?? "";
    /// <summary>The closed box's meter (#202): how full it is (the higher of the two windows), 0 and hidden while unknown.</summary>
    public double LimitPercent => Limit?.Percent ?? 0;
    public string? LimitTip => Limit?.Tip;
    public string LimitName => Limit?.Name ?? "";
    /// <summary>
    /// The two meters under the agent name (#219): the 5 h window on top, the week below, in the usage column (#309, #330) and in each list entry.
    /// Shown for a limit-capable entry; a window without a known level (unknown or reset, #214) is an empty, muted track.
    /// </summary>
    public bool HasMeters => Limit is not null || Note is not null;
    public LimitMeter SessionMeter => Limit is { Rows.Count: > 0 } l ? LimitMeter.From(l.Rows[0]) : LimitMeter.Empty;
    public LimitMeter WeekMeter => Limit is { Rows.Count: > 1 } l ? LimitMeter.From(l.Rows[1]) : LimitMeter.Empty;
    public double SessionMeterPercent => SessionMeter.Percent;
    public double WeekMeterPercent => WeekMeter.Percent;
    public bool SessionMeterWarn => SessionMeter.Warn;
    public bool WeekMeterWarn => WeekMeter.Warn;
    /// <summary>The window is used up and the agent works on credits (#293): the meter takes the credits colour, not the warning.</summary>
    public bool SessionMeterCredits => SessionMeter.Credits;
    public bool WeekMeterCredits => WeekMeter.Credits;
    public bool SessionMeterUnknown => !SessionMeter.Known && !SessionMeter.Absent;
    public bool WeekMeterUnknown => !WeekMeter.Known && !WeekMeter.Absent;
    /// <summary>A window the agent does not have (#231, Codex with only a weekly window): its track is not drawn, and it is not "unknown".</summary>
    public bool SessionMeterAbsent => SessionMeter.Absent;
    public bool WeekMeterAbsent => WeekMeter.Absent;
    /// <summary>The meters' tooltip: both windows with use and reset time, or why the level is unknown.</summary>
    public string? MeterTip => Limit?.Tip ?? Note?.Tip;
    /// <summary>What a screen reader reads for the meters: both windows by name with used share and reset time.</summary>
    public string SessionMeterLabel => SessionMeter.Label is { Length: > 0 } l ? l : Loc.Format("account.limit.hours", "5");
    public string WeekMeterLabel => Limit is { Rows.Count: > 1 } l && l.Rows[1].Label.Length > 0 ? l.Rows[1].Label : Loc.Get("account.limit.week"); // #230: Fable's weekly quota takes the week's place
    /// <summary>One meter's accessible name and tooltip (#313): its window ("5 h" / "Vecka") with used share and reset time, or why it is unknown.</summary>
    public string SessionMeterName => Limit is { Rows.Count: > 0 } l && l.Rows[0].Name.Length > 0 ? l.Rows[0].Name : SessionMeterLabel + ": " + (Note?.Caption ?? Loc.Get("account.limit.unknown"));
    public string WeekMeterName => Limit is { Rows.Count: > 1 } l && l.Rows[1].Name.Length > 0 ? l.Rows[1].Name : WeekMeterLabel + ": " + (Note?.Caption ?? Loc.Get("account.limit.unknown"));
    public string MeterName => Limit is { } l ? string.Join("; ", l.Visible.Select(r => r.Name)) : Note?.Name ?? "";
    /// <summary>What a screen reader reads: "claude, konto Work", or only the agent.</summary>
    public string Name => ShowAccount ? Loc.Format("agent.account.name", Loc.Display("llm", Llm), AccountName) : Loc.Display("llm", Llm);
    public override string ToString() => Name;
}
