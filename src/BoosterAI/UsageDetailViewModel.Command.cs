using System.ComponentModel;

namespace BoosterAI;

/// <summary>
/// "Skicka till agenten" (#353): a text box in the usage detail view, directly under the agent's messages (#358), whose text BoosterAI types into the tab's agent
/// (<see cref="AgentCommand"/>), with what the agent's state allows now, a queue until the next idle, and the tab's receipt.
/// </summary>
public sealed partial class UsageDetailViewModel
{
    private string _commandText = "";
    private bool _commandStarted;

    private AgentCommandState CommandState => Tab.CommandToAgent;

    private void EnsureCommand()
    {
        if (_commandStarted) return;
        _commandStarted = true;
        Tab.PropertyChanged += OnCommandTabChanged;
        CommandState.PropertyChanged += OnCommandStateChanged;
        TakeBackCommand();
    }

    private void StopCommand()
    {
        if (!_commandStarted) return;
        _commandStarted = false;
        Tab.PropertyChanged -= OnCommandTabChanged;
        CommandState.PropertyChanged -= OnCommandStateChanged;
    }

    public CommandAvailability CommandAvailability => _owner.CommandAvailabilityOf(Tab);

    /// <summary>What the user writes; kept while the view is open, and given back when a command was not typed.</summary>
    public string CommandText
    {
        get => _commandText;
        set
        {
            if (!Set(ref _commandText, value ?? "")) return;
            Raise(nameof(CanSendCommand));
        }
    }

    /// <summary>The box takes text: the agent can take a command now or at its next idle, and none waits already.</summary>
    public bool CommandEnabled => AgentCommand.Accepts(CommandAvailability) && !CommandState.IsWaiting;
    public bool CanSendCommand => CommandEnabled && AgentCommand.Prepare(CommandText) is not null;

    /// <summary>The agent is idle: the button sends. Otherwise it queues the text for the next idle.</summary>
    public bool CommandSendsNow => CommandAvailability is var a && (a == CommandAvailability.Ready || !AgentCommand.Accepts(a));
    public string CommandButtonText => Loc.Get(CommandSendsNow ? "usage.detail.command.send" : "usage.detail.command.queue");
    public string CommandButtonTip => Loc.Get(CommandSendsNow ? "usage.detail.command.send.tip" : "usage.detail.command.queue.tip");

    /// <summary>What the agent's state means for the box: how it sends, why it waits, or why it is disabled.</summary>
    public string CommandHint => CommandAvailability switch
    {
        CommandAvailability.Ready => Loc.Get("usage.detail.command.ready"),
        CommandAvailability.Busy => Loc.Get("usage.detail.command.busy"),
        CommandAvailability.Approval => Loc.Get("usage.detail.command.approval"),
        CommandAvailability.Typed => Loc.Get("usage.detail.command.typed"),
        CommandAvailability.Starting => Loc.Get("usage.detail.command.starting"),
        CommandAvailability.Restarting => Loc.Get("usage.detail.command.restarting"),
        CommandAvailability.NeedsRestart => Loc.Get("usage.detail.command.restart"),
        CommandAvailability.Exited => Loc.Get("usage.detail.command.exited"),
        CommandAvailability.NotStarted => Loc.Get("usage.detail.command.notstarted"),
        CommandAvailability.RunOnce => Loc.Get("usage.detail.command.once"),
        CommandAvailability.Shell => Loc.Get("usage.detail.command.shell"),
        _ => Loc.Format("usage.detail.command.unsupported", Loc.Display("llm", Tab.LaunchedAs?.Llm ?? Tab.Llm)),
    };
    /// <summary>A state that keeps the text waiting (a turn, a permission prompt, a draft in the terminal) is marked.</summary>
    public bool CommandHintWarns => CommandAvailability is CommandAvailability.Busy or CommandAvailability.Approval or CommandAvailability.Typed;

    /// <summary>The tab's receipt or where the command stands; empty before the first one.</summary>
    public string CommandReceipt => CommandState.Phase switch
    {
        CommandPhase.Queued => Loc.Get(CommandAvailability == CommandAvailability.Ready ? "usage.detail.command.sending" : "usage.detail.command.queued"),
        CommandPhase.Sending => Loc.Get("usage.detail.command.sending"),
        CommandPhase.Sent => Loc.Format("usage.detail.command.sent", Clock(CommandState.At)),
        CommandPhase.Skipped => Loc.Get("usage.detail.command.skipped." + (CommandState.Reason is "typed" or "invalid" ? CommandState.Reason : "stale")),
        CommandPhase.NoReceipt => Loc.Get(CommandState.Withdrawn ? "usage.detail.command.noreceipt.withdrawn" : "usage.detail.command.noreceipt"),
        CommandPhase.Cancelled => Loc.Get(CommandState.Reason == "gone" ? "usage.detail.command.cancelled.gone" : "usage.detail.command.cancelled"),
        _ => "",
    };
    public bool HasCommandReceipt => CommandReceipt.Length > 0;
    public bool CommandReceiptOk => CommandState.Phase == CommandPhase.Sent;
    public bool CommandReceiptWarns => CommandState.Phase is CommandPhase.Skipped or CommandPhase.NoReceipt
        || CommandState.Phase == CommandPhase.Cancelled && CommandState.Reason == "gone";
    public bool CanCancelCommand => CommandState.Phase == CommandPhase.Queued;

    private static string Clock(DateTime? at) => (at ?? DateTime.Now).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Skicka / Köa: hands the text to the tab's command queue; the box empties once the text is typed.</summary>
    public bool SendCommand()
    {
        if (!CanSendCommand || !_owner.SendCommand(Tab, CommandText)) return false;
        RaiseCommand();
        return true;
    }

    public void CancelCommand()
    {
        _owner.CancelCommand(Tab);
        RaiseCommand();
    }

    private void OnCommandTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The poll raises InputLog for every tab on each reading; state, activity and a restart change the availability too.
        if (e.PropertyName is nameof(TabViewModel.InputLog) or nameof(TabViewModel.StatusText) or nameof(TabViewModel.Activity)
            or nameof(TabViewModel.PendingRestart) or nameof(TabViewModel.Restarting) or nameof(TabViewModel.Llm)) RaiseCommand();
    }

    private void OnCommandStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AgentCommandState.Phase)) return;
        switch (CommandState.Phase)
        {
            // Typed: the text has left the box for good.
            case CommandPhase.Sent: CommandText = ""; break;
            default: TakeBackCommand(); break;
        }
        RaiseCommand();
    }

    /// <summary>
    /// A command that was not typed: its text comes back to the box (unless the user has started on a new one), also when the outcome
    /// came while the view was closed (#356).
    /// </summary>
    private void TakeBackCommand()
    {
        if (CommandState.Phase is not (CommandPhase.Skipped or CommandPhase.NoReceipt or CommandPhase.Cancelled)) return;
        if (CommandState.TakeText() is { } back && CommandText.Length == 0) CommandText = back.TrimEnd('\r');
    }

    private void RaiseCommand()
    {
        foreach (var n in new[] { nameof(CommandAvailability), nameof(CommandEnabled), nameof(CanSendCommand), nameof(CommandSendsNow), nameof(CommandButtonText),
            nameof(CommandButtonTip), nameof(CommandHint), nameof(CommandHintWarns), nameof(CommandReceipt), nameof(HasCommandReceipt), nameof(CommandReceiptOk),
            nameof(CommandReceiptWarns), nameof(CanCancelCommand) }) Raise(n);
    }

    /// <summary>
    /// For --screenshot --fake-command (#353): the box in one state, through the real availability and receipt code, from an invented
    /// tab log (claude idle under bs_pty, a turn, a permission prompt, a draft typed in the terminal, a tab without input requests) and
    /// an invented command; nothing is written or typed.
    /// </summary>
    internal void ShowSampleCommand(string mode)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Tab.LaunchedAs ??= Tab.ToConfig(forLaunch: true);
        var lines = $"{now - 600000} cli-start\n{now - 599000} input-ready protocol=2\n{now - 120000} busy\n{now - 60000} idle\n";
        var activity = Activity.Idle;
        switch (mode)
        {
            case "busy" or "queued": lines += $"{now - 20000} busy\n"; activity = Activity.Busy; break;
            case "approval": lines += $"{now - 20000} busy\n{now - 15000} approval msg=\n"; activity = Activity.Busy; break;
            case "typed": lines += $"{now - 30000} input-typed\n"; break;
            case "restart": lines = $"{now - 600000} cli-start\n{now - 120000} busy\n{now - 60000} idle\n"; break;
            case "sent": lines += $"{now - 30000} input-sent kind=command idle={now - 60000}\n"; break;
            case "skipped": lines += $"{now - 30000} input-skipped reason=typed kind=command idle={now - 60000}\n"; break;
        }
        Tab.SetState(TabState.Running, null, activity: activity);
        Tab.RefreshInputState(TabLog.Parse(lines), DateTime.UtcNow.AddSeconds(-30));
        var sample = Loc.Get("usage.detail.command.sample");
        switch (mode)
        {
            case "ready" or "busy" or "approval" or "typed": CommandText = sample; break;
            case "queued": CommandText = sample; CommandState.Queue(AgentCommand.Prepare(sample)!); break;
            case "sent": CommandState.Queue(AgentCommand.Prepare(sample)!); CommandState.Finish(CommandPhase.Sent, DateTime.Now); break;
            case "skipped": CommandText = sample; CommandState.Queue(AgentCommand.Prepare(sample)!); CommandState.Finish(CommandPhase.Skipped, DateTime.Now, "typed"); break;
        }
        RaiseCommand();
    }
}
