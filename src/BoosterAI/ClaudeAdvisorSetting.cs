namespace BoosterAI;

/// <summary>One model in the advisor setting's list (#303): Claude's alias and its display name.</summary>
public sealed record ClaudeAdvisorChoice(string Id)
{
    public string Label => Id switch { "opus" => "Opus", "fable" => "Fable", _ => Id };
}

/// <summary>
/// Claude's advisor (#303) under Settings → AI agents → Claude: one checkbox and one model for every Claude tab and subtab, whatever
/// the account, saved at once as <see cref="AppConfig.ClaudeAdvisor"/>. Each launch copies it into <see cref="TabConfig.Advisor"/>
/// (<see cref="TabViewModel.ToConfig"/>), where <see cref="AdvisorPolicy"/> still sends <c>--advisor</c> only beside Sonnet or Haiku.
/// </summary>
public sealed partial class MainViewModel
{
    // The model shown while the advisor is off, so turning it on again restores the last choice; Opus until one is made.
    private string _advisorModel = "opus";

    /// <summary>The stored value: "off", "opus" or "fable".</summary>
    internal string ClaudeAdvisor => AdvisorPolicy.NormalizeSetting(_cfg.ClaudeAdvisor);

    public bool ClaudeAdvisorOn
    {
        get => ClaudeAdvisor != AdvisorPolicy.Disabled;
        set
        {
            if (value == ClaudeAdvisorOn) return;
            SetClaudeAdvisor(value ? AdvisorModel : AdvisorPolicy.Disabled);
        }
    }

    public IReadOnlyList<ClaudeAdvisorChoice> ClaudeAdvisorModels { get; } = [.. AdvisorPolicy.Models.Select(m => new ClaudeAdvisorChoice(m))];

    public ClaudeAdvisorChoice SelectedClaudeAdvisorModel
    {
        get => ClaudeAdvisorModels.First(c => c.Id == AdvisorModel);
        set
        {
            if (value is null || value.Id == AdvisorModel) return;
            _advisorModel = value.Id;
            if (ClaudeAdvisorOn) SetClaudeAdvisor(value.Id);
            else Raise();
        }
    }

    private string AdvisorModel => ClaudeAdvisorOn ? ClaudeAdvisor : _advisorModel;

    private void SetClaudeAdvisor(string value)
    {
        _cfg.ClaudeAdvisor = value;
        if (value != AdvisorPolicy.Disabled) _advisorModel = value;
        Save();
        ClaudeAdvisorChanged();
    }

    /// <summary>The setting changed here or in another instance: the page follows and running Claude tabs show as changed.</summary>
    internal void ClaudeAdvisorChanged()
    {
        if (ClaudeAdvisor != AdvisorPolicy.Disabled) _advisorModel = ClaudeAdvisor;
        Raise(nameof(ClaudeAdvisorOn));
        Raise(nameof(SelectedClaudeAdvisorModel));
        foreach (var t in Tabs) t.AdvisorChanged();
    }
}
