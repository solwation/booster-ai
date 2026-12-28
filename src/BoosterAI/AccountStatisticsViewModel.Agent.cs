namespace BoosterAI;

/// <summary>The top of the account's page: the levels its box on the start page shows (#786), and the agent's settings (#787).</summary>
public sealed partial class AccountStatisticsViewModel
{
    /// <summary>The account's box as it is now; the row is rebuilt when accounts come and go.</summary>
    public ModelGaugeBox Levels => _owner.ModelGaugeItems.FirstOrDefault(b => b.Agent == Agent && b.Key == _card.Key) ?? _card;

    /// <summary>When the levels were read, or why they are not current. A needed login has its own notice at the top of the page.</summary>
    public string LevelsNote => Levels.IsOld && Trouble is null ? Levels.Old
        : _owner.LevelsReadAt(Agent, _card.Key) is { } at ? Loc.Format("account.limit.old.at", HumanTime.Since(at, _owner.LimitsClock())) : "";
    public bool HasLevelsNote => LevelsNote.Length > 0;
    public string LevelsMissing => Levels.Note.Length > 0 ? Levels.Note : Loc.Get("usage.detail.unknown");

    public MainViewModel Main => _owner;
    public AgentInfo Settings => _owner.Setup.Agents.First(a => a.Cli == Agent);
    public string Title => Settings.DisplayName;
    public string SettingsTitle => Loc.Format("stats.settings.title", Title);
    public string SettingsScope => Loc.Get(Settings.SupportsAccounts ? "stats.settings.scope.accounts" : "stats.settings.scope");
    public string SettingsMissing => Loc.Format("stats.settings.missing", Title);
    public bool CanOpenAccounts => Settings is { IsInstalled: true, SupportsAccounts: true };

    /// <summary>How the last change made here went; the main page's status line and error banner are hidden behind this page.</summary>
    public string SettingsResult { get; private set; } = "";
    public bool HasSettingsResult => SettingsResult.Length > 0;
    public bool SettingsFailed { get; private set; }

    internal void SetSettingsResult(string text, bool failed)
    {
        (SettingsResult, SettingsFailed) = (text, failed);
        foreach (var name in new[] { nameof(SettingsResult), nameof(HasSettingsResult), nameof(SettingsFailed) }) Raise(name);
    }

    /// <summary>
    /// Asks with <paramref name="confirm"/> and writes the picked mode, as in Settings. A cancelled question leaves mode and result alone.
    /// </summary>
    internal async Task ChangeModeAsync(AgentInfo agent, Func<AgentInfo, Task<bool>> confirm, bool repair)
    {
        var asked = false;
        var applied = await _owner.ChooseAgentModeAsync(agent, async a =>
        {
            SetSettingsResult("", false);
            return asked = await confirm(a);
        }, repair);
        if (applied) SetSettingsResult(_owner.Status, false);
        else if (asked && _owner.Error is { IsVisible: true, Kind: ErrorKind.AgentConfig }) SetSettingsResult(_owner.Error.Text, true);
    }

    private void RaiseLevels()
    {
        foreach (var name in new[] { nameof(Levels), nameof(LevelsNote), nameof(HasLevelsNote), nameof(LevelsMissing) }) Raise(name);
    }
}
