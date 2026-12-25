using System.Collections.ObjectModel;
using System.ComponentModel;

namespace BoosterAI;

internal sealed record AgentModelSelection(string Agent, string Account, string Model, string Effort = Catalog.StandardEffort);
/// <summary>
/// One entry of the picker's agent list, kept as the same object for its agent and account while the picker is open (#671):
/// a new model's quota or a refreshed list updates <see cref="Choice"/> in place, so the open list keeps its selection and
/// scroll position instead of getting new items.
/// </summary>
internal sealed class PickerAgent(AgentChoice choice, bool isCurrent) : Observable
{
    private AgentChoice _choice = choice;
    private bool _unavailable;
    public AgentChoice Choice { get => _choice; internal set { if (Set(ref _choice, value)) Raise(nameof(Name)); } }
    public bool IsCurrent { get; } = isCurrent;
    /// <summary>The selected entry is no longer in the agent list (agent or account removed meanwhile); it stays selected and flagged.</summary>
    public bool Unavailable { get => _unavailable; internal set => Set(ref _unavailable, value); }
    public string Name => Choice.Name;
    internal bool Is(string agent, string account) => Choice.Llm == agent && Choice.AccountId == account;
    public override string ToString() => Name;
}
internal sealed record PickerModel(string Id, bool IsCurrent)
{
    /// <summary>The agent's own name for the model when it gives one (#776), else the id.</summary>
    public string Title { get; } = Catalog.ModelName(Id) ?? Id;
    /// <summary>The id is shown below a name, since it is what the custom field and the CLI take.</summary>
    public bool HasName => Title != Id;
}
internal sealed record PickerEffort(string Id, string Label, bool IsCurrent);
internal sealed record PickerRestartAnswer(RestartChoice Choice, bool? SendContext);

/// <summary>
/// One draft for one exact tab/session generation. Browsing never mutates the tab. The same picker also edits the AI assistant's
/// plain selection (#670, <see cref="AgentModelPickerViewModel(MainViewModel)"/>): no tab, session, restart or context, and
/// confirming only saves the selection.
/// </summary>
internal sealed class AgentModelPickerViewModel : Observable, IDisposable
{
    private readonly TabViewModel? _tab;
    /// <summary>The tab the draft belongs to; only the tab picker has one (<see cref="ForAssistant"/> is false).</summary>
    internal TabViewModel Tab => _tab ?? throw new InvalidOperationException("The AI assistant's picker has no tab.");
    internal bool ForAssistant => _tab is null;
    private readonly MainViewModel _owner;
    private readonly TabSession? _session;
    private readonly string? _track;
    private readonly long? _cliStart;
    private readonly string? _stream;
    private readonly bool _alive, _pending, _starting;
    private readonly SwitchPlan? _pendingSwitch, _autoSwitch;
    private readonly string? _switchPrompt;
    private readonly bool? _sendContext;
    private readonly (string Llm, string Account, string Model)? _switchedFrom;
    private readonly AgentModelSelection _original;
    private readonly string _originalName;
    private PickerAgent? _agent;
    private string _model;
    private string _effort;
    private bool _busy, _applied, _disposed, _refreshing;
    private string _error = "";
    private readonly Dictionary<(string, string), string> _draftModels = [];
    private readonly Dictionary<(string, string), string> _draftEfforts = [];

    internal AgentModelPickerViewModel(TabViewModel tab)
    {
        _tab = tab; _owner = tab.Owner; _session = tab.Session; _track = tab.TrackId; _cliStart = tab.CliStartAt;
        _sendContext = tab.SendContext; _pendingSwitch = tab.PendingSwitch; _autoSwitch = tab.AutoSwitch; _switchPrompt = tab.SwitchPrompt; _switchedFrom = tab.SwitchedFrom;
        _originalName = tab.SelectedAgentChoice?.Name ?? Loc.Display("llm", tab.Llm);
        _stream = ReadStream();
        _alive = tab.IsAlive; _pending = tab.PendingRestart; _starting = tab.IsStarting;
        _original = new(tab.Llm, tab.Account, tab.Model, Catalog.SupportsEffort(tab.Llm) ? tab.Effort : Catalog.StandardEffort);
        _model = tab.Model;
        _effort = _original.Effort;
        RefreshChoices(); tab.PropertyChanged += OnTabChanged;
    }
    /// <summary>The AI assistant's selection (#670, Settings → AI assistance): Claude or Codex with their accounts, model and effort.</summary>
    internal AgentModelPickerViewModel(MainViewModel owner)
    {
        _owner = owner;
        _original = owner.AssistantSelection;
        _model = _original.Model; _effort = _original.Effort;
        RefreshChoices();
        _originalName = _agent?.Name ?? Loc.Display("llm", _original.Agent);
    }
    public string Heading => _tab is null ? Loc.Get("agentPicker.assistant.heading") : Loc.Format("agentPicker.heading", Tab.Name);
    public string CurrentText => Loc.Format("agentPicker.current", _originalName, WithEffort(_original.Agent, _original.Model, _original.Effort));
    private readonly ObservableCollection<PickerAgent> _agents = [];
    /// <summary>Updated in place (#671): the list's items keep their identity, so a refresh never replaces the bound list.</summary>
    public IReadOnlyList<PickerAgent> Agents => _agents;
    public PickerAgent? Agent
    {
        get => _agent;
        set
        {
            if (value is null || _refreshing || _agent == value) return;
            if (_agent is { } old)
            {
                _draftModels[(old.Choice.Llm, old.Choice.AccountId)] = _model;
                if (Catalog.SupportsEffort(old.Choice.Llm)) _draftEfforts[(old.Choice.Llm, old.Choice.AccountId)] = _effort;
            }
            _agent = value;
            _model = _draftModels.GetValueOrDefault((value.Choice.Llm, value.Choice.AccountId))
                ?? RememberedModel(value.Choice.Llm, value.Choice.AccountId);
            _effort = Catalog.SupportsEffort(value.Choice.Llm)
                ? (_draftEfforts.GetValueOrDefault((value.Choice.Llm, value.Choice.AccountId))
                    ?? RememberedEffort(value.Choice.Llm, value.Choice.AccountId))
                : Catalog.StandardEffort;
            Raise(nameof(Agent)); Raise(nameof(Models)); Raise(nameof(Model)); Raise(nameof(SelectedModel)); Raise(nameof(IsAi));
            Raise(nameof(SupportsEffort)); Raise(nameof(Efforts)); Raise(nameof(Effort)); Raise(nameof(SelectedEffort));
            RefreshChoices(); Changed();
        }
    }
    /// <summary>A tab recalls its earlier choices per agent; the assistant returns to its saved one, or keeps what still fits.</summary>
    private string RememberedModel(string agent, string account) => _tab?.PickerRememberedModel(agent, account)
        ?? (agent == _original.Agent && account == _original.Account ? _original.Model : Catalog.ModelsFor(agent).Contains(_model) ? _model : Catalog.StandardModel);
    private string RememberedEffort(string agent, string account) => _tab?.PickerRememberedEffort(agent, account)
        ?? (agent == _original.Agent && account == _original.Account ? _original.Effort : Catalog.EffortsFor(agent).Contains(_effort) ? _effort : Catalog.StandardEffort);
    public bool IsAi => Agent?.Choice.Llm != Catalog.ShellOnly;
    public bool SupportsEffort => Catalog.SupportsEffort(Agent?.Choice.Llm ?? _original.Agent);
    public IReadOnlyList<PickerModel> Models => Catalog.ModelsFor(Agent?.Choice.Llm ?? _original.Agent)
        .Select(id => new PickerModel(id, Agent?.Choice.Llm == _original.Agent && Agent?.Choice.AccountId == _original.Account && id == _original.Model)).ToList();
    public PickerModel? SelectedModel { get => Models.FirstOrDefault(m => m.Id == _model); set { if (value is not null) Model = value.Id; } }
    public string Model { get => _model; set { if (Set(ref _model, value ?? "")) { Raise(nameof(SelectedModel)); RefreshChoices(); Changed(); } } }
    public IReadOnlyList<PickerEffort> Efforts => Catalog.EffortsFor(Agent?.Choice.Llm ?? _original.Agent)
        .Select(id => new PickerEffort(id, Loc.Display("effort", id), Agent?.Choice.Llm == _original.Agent && Agent?.Choice.AccountId == _original.Account && id == _original.Effort)).ToList();
    public PickerEffort? SelectedEffort { get => Efforts.FirstOrDefault(e => e.Id == _effort) ?? Efforts.FirstOrDefault(); set { if (value is not null) Effort = value.Id; } }
    public string Effort
    {
        get => _effort;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? Catalog.StandardEffort : value.Trim();
            if (Set(ref _effort, next)) { Raise(nameof(SelectedEffort)); Changed(); }
        }
    }
    public AgentModelSelection Selection => new(Agent?.Choice.Llm ?? _original.Agent, Agent?.Choice.AccountId ?? _original.Account, IsAi ? Model.Trim() : Catalog.StandardModel, SupportsEffort ? _effort : Catalog.StandardEffort);
    public bool Busy { get => _busy; private set { Set(ref _busy, value); Changed(); } }
    public bool CanApply => !Busy && !_applied && IsCurrent && Agent is { Unavailable: false } && (!IsAi || Catalog.IsSafeModel(Model.Trim())) && (!SupportsEffort || Catalog.IsSafeEffort(_effort)) && AccountExists;
    /// <summary>
    /// Whether the draft still belongs to this tab. A picker opened while the tab starts survives the ordinary progress of that
    /// start (cli-start, alive, track) as long as it is the same session and the tab is alive; closing, removing, Close all, another
    /// restart or a different session still make it stale. The assistant's draft (#670) belongs to no tab and stays current while open.
    /// </summary>
    public bool IsCurrent => _tab is null ? !_disposed : TabIsCurrent;
    private bool TabIsCurrent => !_disposed && _owner.Tabs.Contains(Tab) && !_owner.IsClosingAll && !Tab.IsClosing && !Tab.Restarting
        && (_starting ? StartupContinues : Tab.Session == _session && Tab.TrackId == _track && Tab.CliStartAt == _cliStart && Tab.IsAlive == _alive)
        && Tab.PendingRestart == _pending && Tab.PendingSwitch == _pendingSwitch && Tab.AutoSwitch == _autoSwitch
        && Tab.SendContext == _sendContext && Tab.SwitchPrompt == _switchPrompt && Tab.SwitchedFrom == _switchedFrom
        && new AgentModelSelection(Tab.Llm, Tab.Account, Tab.Model, Catalog.SupportsEffort(Tab.Llm) ? Tab.Effort : Catalog.StandardEffort) == _original && (_starting || CurrentLog());
    private bool StartupContinues => Tab.IsAlive && !Tab.RestartQueued && (_session is null || Tab.Session == _session);
    private bool CurrentLog()
    {
        if (_session is null || _track is null || !_alive) return true;
        return (_stream is null || ReadStream() == _stream) && _session.ReadLog(_track) is { Exited: false, CliExit: null } log && log.CliStartAt == _cliStart;
    }
    private string? ReadStream()
    {
        if (_session is null || _track is null) return null;
        try { using var snapshot = _session.Mirror(_track); return snapshot?.ReadHeader()?.Stream; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
    private bool AccountExists => Selection.Account.Length == 0 || !string.IsNullOrWhiteSpace(_owner.AccountDirectory(Selection.Agent, Selection.Account));
    public string Error => !IsCurrent ? Loc.Get("agentPicker.stale") : Agent is { Unavailable: true } a ? Loc.Format("agentPicker.unavailable", a.Name) : _error;
    public bool HasError => Error.Length > 0;
    private static string WithEffort(string llm, string model, string effort) =>
        Catalog.DisplayEffort(llm, effort) is { Length: > 0 } e ? model + " · " + e : model;
    public string DraftText => Loc.Format("agentPicker.draft", Agent?.Name ?? "", IsAi ? WithEffort(Agent?.Choice.Llm ?? _original.Agent, Model, _effort) : Loc.Get("agentPicker.noModel"));
    private void Changed() { foreach (var name in new[] { nameof(CanApply), nameof(Error), nameof(HasError), nameof(DraftText) }) Raise(name); }
    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.AgentChoices)) RefreshChoices();
        if (e.PropertyName == nameof(TabViewModel.Models)) { Raise(nameof(Models)); Raise(nameof(SelectedModel)); }
        Changed();
    }
    public void RefreshValidity() => Changed();
    /// <summary>
    /// Brings the agent list up to date for the draft's model (its Fable quota) and the current agents and quotas of the tab or,
    /// for the AI assistant (#670), its choices. #671: a new list object made the open window's list drop its selected agent and
    /// jump to another scroll position, so entries are updated in place and only added or removed ones change the list. A selected
    /// entry that left the list stays, flagged as unavailable, instead of being deselected without a word.
    /// </summary>
    private void RefreshChoices()
    {
        _refreshing = true;
        try
        {
            var existing = _agents.ToList();
            var next = new List<PickerAgent>();
            var choices = _tab is null ? _owner.AssistantChoices(_agent?.Choice.Llm ?? _original.Agent, _model) : Tab.AgentChoicesForModel(_agent?.Choice.Llm ?? _original.Agent, _model);
            foreach (var choice in choices)
            {
                var item = existing.FirstOrDefault(a => a.Is(choice.Llm, choice.AccountId));
                if (item is null) item = new PickerAgent(choice, choice.Llm == _original.Agent && choice.AccountId == _original.Account);
                else { existing.Remove(item); item.Choice = choice; item.Unavailable = false; }
                next.Add(item);
            }
            if (_agent is { } kept && !next.Contains(kept))
            {
                kept.Unavailable = true;
                next.Insert(Math.Clamp(_agents.IndexOf(kept), 0, next.Count), kept);
            }
            Sync(next);
            var agent = _agent ?? next.FirstOrDefault(a => a.Is(_original.Agent, _original.Account));
            if (!ReferenceEquals(agent, _agent)) { _agent = agent; Raise(nameof(Agent)); }
        }
        finally { _refreshing = false; }
    }
    /// <summary>Removes, moves and inserts only what differs, so the selected entry is never removed and re-added.</summary>
    private void Sync(List<PickerAgent> next)
    {
        for (var i = _agents.Count - 1; i >= 0; i--)
            if (!next.Contains(_agents[i])) _agents.RemoveAt(i);
        for (var i = 0; i < next.Count; i++)
        {
            if (i < _agents.Count && ReferenceEquals(_agents[i], next[i])) continue;
            var at = _agents.IndexOf(next[i]);
            if (at >= 0) _agents.Move(at, i); else _agents.Insert(i, next[i]);
        }
    }
    internal async Task<bool> ApplyAsync(Func<TabConfig, bool, Task<PickerRestartAnswer>> confirm, Action<TabViewModel>? restart = null)
    {
        if (!CanApply) return false;
        var selection = Selection;
        if (selection == _original) { _applied = true; return true; }
        if (_tab is null) { _owner.SetAssistantSelection(selection); _applied = true; return true; }
        if (_alive && Tab.LaunchedAs?.Llm == Catalog.ShellOnly) { _error = Loc.Get("agentPicker.shell"); Changed(); return false; }
        var next = Tab.ToConfig(forLaunch: true); next.Llm = selection.Agent; next.Account = selection.Account; next.Model = selection.Model; next.Effort = selection.Effort;
        next.AccountDirectory = _owner.AccountDirectory(selection.Agent, selection.Account);
        var validation = Launcher.Validate([next]);
        if (validation.Length > 0) { _error = validation; Changed(); return false; }
        Busy = true;
        try
        {
            if (await TrySwitchLiveAsync(selection, next)) return true;
            return await AskAndCommitAsync(selection, next, confirm, restart);
        }
        finally { Busy = false; }
    }
    /// <summary>
    /// #615: a change of only Modell and/or effort on an idle, running tab of a supported Agent is typed into its CLI
    /// (<see cref="LiveModelSwitch"/>) instead of restarting it. The tab takes the selection only once the CLI confirmed every command;
    /// anything less returns false and the caller asks the restart question as before. A confirmed part still updates what the
    /// running CLI is known to use (LaunchedAs), so quotas and automatic switches follow it.
    /// </summary>
    private async Task<bool> TrySwitchLiveAsync(AgentModelSelection selection, TabConfig next)
    {
        if (!_alive || _starting || Tab.IsStarting || Tab.LaunchedAs is not { } launched) return false;
        if (selection.Agent != _original.Agent || selection.Account != _original.Account) return false;
        var target = LiveModelSwitch.Switched(next, null, null);
        target.CompactTokens = _owner.CompactTokens(selection.Agent, selection.Model, Tab.Orkester && Tab.CanOrkester, next.AccountDirectory);
        if (LiveModelSwitch.Plan(launched, target) is not { Count: > 0 } steps) return false;
        var result = await _owner.SwitchModelLiveAsync(Tab, steps);
        if (!result.Sent) return false;
        var done = steps.Take(result.Confirmed).ToList();
        if (done.Count > 0 && Tab.LaunchedAs == launched)
        {
            var running = LiveModelSwitch.Switched(launched, done.LastOrDefault(s => s.Model is not null)?.Model, done.LastOrDefault(s => s.Effort is not null)?.Effort);
            Tab.LaunchedAs = running;
            if (Tab.Session is { } session && Tab.TrackId is { } id) session.SaveTab(id, running);
        }
        if (done.Count < steps.Count || !IsCurrent)
        {
            _owner.ShowStatus(Loc.Format("agentPicker.live.failed", Tab.Name.Trim()));
            return false;
        }
        Tab.PendingSwitch = null; Tab.AutoSwitch = null; Tab.SwitchPrompt = null; Tab.SwitchedFrom = null;
        Tab.ApplyPickerSelection(selection);
        _applied = true;
        _owner.Save();
        _owner.ShowStatus(Loc.Format("agentPicker.live.done", Tab.Name.Trim(), WithEffort(selection.Agent, selection.Model, selection.Effort)));
        return true;
    }
    /// <summary>
    /// The saved-selection step: asks (for a live or starting tab) whether to restart now or later, then commits the
    /// selection to the tab in one go. Kept separate from <see cref="ApplyAsync"/> so a live switch can be tried before it.
    /// </summary>
    private async Task<bool> AskAndCommitAsync(AgentModelSelection selection, TabConfig next, Func<TabConfig, bool, Task<PickerRestartAnswer>> confirm, Action<TabViewModel>? restart)
    {
        PickerRestartAnswer answer = new(RestartChoice.Cancel, null);
        if (_alive)
        {
            var resumes = Tab.LaunchedAs is { } launched && Launcher.CanResume(launched, next) && !_owner.SharesConversationDirectory(Tab, launched.Llm);
            var askContext = _owner.AsksSwitchHandoff && !resumes && Handoff.Applies(Tab.LaunchedAs, next);
            answer = await confirm(next, askContext);
            if (!IsCurrent || answer.Choice == RestartChoice.Cancel) return false;
        }
        if (!IsCurrent || !AccountExists) return false;
        // Replace old automatic-switch metadata only after approval. No intermediate choice or save.
        Tab.PendingSwitch = null; Tab.AutoSwitch = null; Tab.SwitchPrompt = null; Tab.SwitchedFrom = null;
        Tab.ApplyPickerSelection(selection);
        _applied = true;
        Tab.SendContext = answer.SendContext;
        // While the tab still starts, "now" cannot interrupt its logo or CLI update safely: it is queued to run once the CLI is up.
        var startingNow = _alive && Tab.IsStarting;
        var queue = _alive && (answer.Choice == RestartChoice.Now && startingNow);
        Tab.PendingRestart = queue;
        _owner.Save();
        if (_alive && answer.Choice == RestartChoice.Now)
        {
            if (startingNow) _owner.ShowStatus(Loc.Format("agentPicker.restart.queued", Tab.Name.Trim()));
            else (restart ?? (t => _owner.RestartChanged(t)))(Tab);
        }
        return true;
    }
    public void Dispose() { if (_disposed) return; _disposed = true; if (_tab is not null) _tab.PropertyChanged -= OnTabChanged; }
}

public sealed partial class TabViewModel
{
    internal string PickerRememberedModel(string agent, string account) => agent == Llm && account == Account ? Model
        : RecalledModel(agent, account) ?? (Catalog.ModelsFor(agent).Contains(Model) ? Model : Catalog.StandardModel);
    internal string PickerRememberedEffort(string agent, string account) => agent == Llm && account == Account ? Effort
        : RecalledEffort(agent, account) ?? (Catalog.EffortsFor(agent).Contains(Effort) ? Effort : Catalog.StandardEffort);
    /// <summary>Every notification observes the final tuple; no transient default account/model can clear a queued restart.</summary>
    internal void ApplyPickerSelection(AgentModelSelection choice)
    {
        RememberModel(); RememberEffort();
        _llm = choice.Agent; _account = choice.Account; _model = choice.Model; _effort = choice.Effort;
        RememberModel(); RememberEffort();
        foreach (var name in new[] { nameof(Llm), nameof(Account), nameof(Model), nameof(Effort), nameof(Models), nameof(IsAi), nameof(CanOrkester), nameof(CanInstallOrkester) }) Raise(name);
        AccountsChanged(); _owner.CheckCommands(this); StartCommandChanged(); _owner.OrchestraColumnChanged(); _owner.SetupRowsChanged(); ChoiceChanged();
    }
    public string AgentModelChoiceText
    {
        get
        {
            if (!IsAi) return SelectedAgentChoice?.Name ?? "";
            var detail = TerminalViewModel.ModelOf(Llm, Model, Effort);
            return SelectedAgentChoice?.Name + " · " + (detail.Length > 0 ? detail : Model);
        }
    }
}
