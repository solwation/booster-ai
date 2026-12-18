namespace BoosterAI;

/// <summary>
/// Settings → AI assistance (#665): the agent, model, account and effort the AI assistant (<see cref="IAssistant"/>) runs with,
/// chosen once for every function that uses it, and the functions' switches. Both functions are off by default. Since #670 the
/// choice is made in the tabs' Agent and Model picker (<see cref="AgentModelPickerViewModel"/> for a plain selection), opened from
/// one button that shows it the way a tab's agent button does.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The agents the assistant supports: Claude Code and Codex, as the voice rewrite did.</summary>
    internal static readonly IReadOnlyList<string> AssistantAgents = ["claude", "codex"];
    public string AssistantAgent => _cfg.AssistantAgent;
    public string AssistantModel => _cfg.AssistantModel;
    /// <summary>The saved effort when the agent supports it (#670), otherwise standard.</summary>
    public string AssistantEffort => Catalog.EffortsFor(AssistantAgent).Contains(_cfg.AssistantEffort) ? _cfg.AssistantEffort : Catalog.StandardEffort;
    /// <summary>The assistant's choice as the picker edits it.</summary>
    internal AgentModelSelection AssistantSelection => new(AssistantAgent, _cfg.AssistantAccount, AssistantModel, AssistantEffort);
    /// <summary>The picker's roster for the assistant: Claude and Codex with their accounts and quotas; a removed saved account stays listed.</summary>
    internal IReadOnlyList<AgentChoice> AssistantChoices(string agent, string model) =>
        TabViewModel.AgentChoicesFor(this, AssistantAgents, agent, model, AssistantAgent, _cfg.AssistantAccount);
    /// <summary>The roster entry of the saved choice, for the button's account pill.</summary>
    public AgentChoice? AssistantChoice => AssistantChoices(AssistantAgent, AssistantModel).FirstOrDefault(c => c.Llm == AssistantAgent && c.AccountId == _cfg.AssistantAccount);
    public string AssistantAccountText => AssistantChoice is { ShowAccount: true, AccountName: { Length: > 0 } name } ? name : "";
    public bool AssistantHasAccount => AssistantAccountText.Length > 0;
    /// <summary>The model, with a non-standard effort after it, as on a tab's agent button.</summary>
    public string AssistantModelText => TerminalViewModel.ModelOf(AssistantAgent, AssistantModel, AssistantEffort);
    /// <summary>What a screen reader reads for the button: agent and account, model and effort.</summary>
    public string AssistantChoiceText => (AssistantChoice?.Name ?? Loc.Display("llm", AssistantAgent)) + " · " + AssistantModelText;
    /// <summary>The picker's confirmed choice (#670): saved at once; nothing else, no tab, changes.</summary>
    internal void SetAssistantSelection(AgentModelSelection choice)
    {
        if (!AssistantAgents.Contains(choice.Agent)) return;
        _cfg.AssistantAgent = choice.Agent; _cfg.AssistantAccount = choice.Account;
        _cfg.AssistantModel = string.IsNullOrWhiteSpace(choice.Model) ? Catalog.StandardModel : choice.Model;
        _cfg.AssistantEffort = Catalog.EffortsFor(choice.Agent).Contains(choice.Effort) ? choice.Effort : Catalog.StandardEffort;
        AssistantChoiceChanged();
        Save();
    }
    internal void AssistantChoiceChanged()
    {
        foreach (var name in new[] { nameof(AssistantAgent), nameof(AssistantModel), nameof(AssistantEffort), nameof(AssistantChoice), nameof(AssistantAccountText),
            nameof(AssistantHasAccount), nameof(AssistantModelText), nameof(AssistantChoiceText) }) Raise(name);
    }
    /// <summary>The saved account still exists (the default account always does).</summary>
    internal bool AssistantAccountAvailable =>
        string.IsNullOrEmpty(_cfg.AssistantAccount) || !string.IsNullOrWhiteSpace(AccountDirectory(AssistantAgent, _cfg.AssistantAccount));

    /// <summary>Röstförbättring: the voice popup can improve dictated text with the assistant. Off: no AI improvement is shown.</summary>
    public bool AssistantVoice { get => _cfg.AssistantVoice; set { _cfg.AssistantVoice = value; Raise(); Raise(nameof(VoiceAutoRewriteActive)); } }
    /// <summary>AI-övervakning (#666, MainViewModel.Monitor.cs): summarizes the open tabs and flags what needs the user.</summary>
    public bool AssistantMonitor
    {
        get => _cfg.AssistantMonitor;
        set { if (_cfg.AssistantMonitor == value) return; _cfg.AssistantMonitor = value; Raise(); MonitorSwitched(); }
    }

    /// <summary>
    /// A question to the assistant with the chosen agent, model, account and effort, for a function that is on (#666 reuses it).
    /// Throws <see cref="AssistantException"/> with the code "account" when the saved account no longer exists (#673): an empty
    /// directory means the agent's default account, so no function may silently run on that account instead of the chosen one.
    /// </summary>
    internal AssistantRequest AssistantRequestFor(string instruction, string input) =>
        AssistantAccountAvailable
            ? new(AssistantAgent, AssistantModel, AccountDirectory(AssistantAgent, _cfg.AssistantAccount) ?? "", WslDistro, instruction, input, AssistantEffort)
            : throw new AssistantException("account");
}
