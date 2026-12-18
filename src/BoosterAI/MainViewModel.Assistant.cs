namespace BoosterAI;

/// <summary>
/// Settings → AI assistance (#665): the agent, model and account the AI assistant (<see cref="IAssistant"/>) runs with, chosen
/// once for every function that uses it, and the functions' switches. Both functions are off by default.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The agents the assistant supports: Claude Code and Codex, as the voice rewrite did.</summary>
    public IReadOnlyList<string> AssistantAgents { get; } = ["claude", "codex"];
    public string AssistantAgent
    {
        get => _cfg.AssistantAgent;
        set
        {
            if (!AssistantAgents.Contains(value) || _cfg.AssistantAgent == value) return;
            _cfg.AssistantAgent = value; _cfg.AssistantAccount = ""; _cfg.AssistantModel = Catalog.StandardModel;
            Raise(); Raise(nameof(AssistantModels)); Raise(nameof(AssistantModel)); Raise(nameof(AssistantAccounts)); Raise(nameof(AssistantAccount));
        }
    }
    public IReadOnlyList<string> AssistantModels => Catalog.ModelsFor(AssistantAgent);
    public string AssistantModel { get => _cfg.AssistantModel; set { if (string.IsNullOrEmpty(value)) return; _cfg.AssistantModel = value; Raise(); } }
    /// <summary>The agent's default account and its extra accounts; a saved account that no longer exists shows as missing.</summary>
    public IReadOnlyList<VoiceChoice> AssistantAccounts
    {
        get
        {
            var choices = new[] { new VoiceChoice("", DefaultAccountName(AssistantAgent)) }.Concat(AccountsFor(AssistantAgent).Select(a => new VoiceChoice(a.Id, a.Name))).ToList();
            if (!choices.Any(a => a.Id == _cfg.AssistantAccount)) choices.Add(new(_cfg.AssistantAccount, Loc.Get("voice.account.missing")));
            return choices;
        }
    }
    public VoiceChoice? AssistantAccount { get => AssistantAccounts.FirstOrDefault(a => a.Id == _cfg.AssistantAccount); set { if (value is null) return; _cfg.AssistantAccount = value.Id; Raise(); } }
    /// <summary>The saved account still exists (the default account always does).</summary>
    internal bool AssistantAccountAvailable =>
        string.IsNullOrEmpty(_cfg.AssistantAccount) || !string.IsNullOrWhiteSpace(AccountDirectory(AssistantAgent, _cfg.AssistantAccount));

    /// <summary>Röstförbättring: the voice popup can improve dictated text with the assistant. Off: no AI improvement is shown.</summary>
    public bool AssistantVoice { get => _cfg.AssistantVoice; set { _cfg.AssistantVoice = value; Raise(); Raise(nameof(VoiceAutoRewriteActive)); } }
    /// <summary>AI-övervakning (#666). Only a setting until #666 lands: the checkbox stays disabled while <see cref="AssistantMonitorAvailable"/> is false.</summary>
    public bool AssistantMonitor { get => _cfg.AssistantMonitor; set { _cfg.AssistantMonitor = value; Raise(); } }
    /// <summary>Whether AI monitoring exists yet; #666 turns it on.</summary>
    public bool AssistantMonitorAvailable => false;

    /// <summary>A question to the assistant with the chosen agent, model and account, for a function that is on (#666 reuses it).</summary>
    internal AssistantRequest AssistantRequestFor(string instruction, string input) =>
        new(AssistantAgent, AssistantModel, AccountDirectory(AssistantAgent, _cfg.AssistantAccount) ?? "", WslDistro, instruction, input);
}
