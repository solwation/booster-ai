namespace BoosterAI;

/// <summary>
/// #785: logging in to the shown agent and account from its usage page, which a gauge box on the start page opens, instead of through
/// Settings. The same login tab as on the Accounts page; the page itself says why a login is needed and how the login goes.
/// </summary>
public sealed partial class AccountStatisticsViewModel
{
    private bool _neededLogin;

    public bool CanLogin => Accounts.HasLogin(Agent);

    /// <summary>The login is a likely reason that the levels are not current; not while a login just made is being read.</summary>
    public bool NeedsLogin => CanLogin && Notice is not { Running: true, Failed: false } && Trouble is not null;

    public string LoginText => Loc.Get(NeedsLogin || _card.Known ? "account.login.again" : "account.login");
    public string LoginName => LoginText + ": " + AgentName + " " + Account;

    /// <summary>The latest login's course, else why one is needed; both after a login that did not finish or did not help.</summary>
    public string LoginMessage => string.Join("\n", new[] { Notice?.Text, NeedsLogin ? Trouble : null }.Where(t => !string.IsNullOrEmpty(t)));
    public bool HasLoginMessage => LoginMessage.Length > 0;
    public bool LoginWarns => NeedsLogin || Notice?.Failed == true;

    private LoginNotice? Notice => _owner.LoginNoticeOf(Agent, _card.Key);
    private string? Trouble => _owner.LoginTroubleOf(Agent, _card.Key) switch
    {
        QuotaReadStatus.Authentication => Loc.Get("stats.login.expired"),
        QuotaReadStatus.Unavailable => Loc.Get("account.limit.old.unavailable"),
        _ => null,
    };

    internal void Login() => _owner.LoginTo(Agent, _card.Key, Account);

    /// <summary>While the page shows. A finished login's message from an earlier visit is old news.</summary>
    internal void FollowLogin()
    {
        if (Notice is { Running: false }) _owner.SetLoginNotice(Agent, _card.Key, null);
        _neededLogin = Trouble is not null;
        _owner.AccountLoginChanged += OnLoginChanged;
    }

    internal void StopFollowingLogin() => _owner.AccountLoginChanged -= OnLoginChanged;

    private void OnLoginChanged()
    {
        RaiseLevels();
        foreach (var name in new[] { nameof(NeedsLogin), nameof(LoginText), nameof(LoginName), nameof(LoginMessage), nameof(HasLoginMessage), nameof(LoginWarns) }) Raise(name);
        var needed = Trouble is not null;
        // The account can be read again: its quota history and today's bars follow without reopening the page.
        if (_neededLogin && !needed)
        {
            RaiseQuota();
            RefreshToday();
        }
        _neededLogin = needed;
    }
}

/// <summary>How a login opened by BoosterAI goes (#785). <paramref name="Running"/>: its tab is open, or the account is read after it.</summary>
internal sealed record LoginNotice(string Text, bool Failed, bool Running);

public sealed partial class MainViewModel
{
    private readonly Dictionary<(string Agent, string Key), LoginNotice> _loginNotices = [];

    /// <summary>A login started or finished, or the accounts' levels changed (#785); on the UI thread.</summary>
    internal event Action? AccountLoginChanged;
    internal bool FollowsLogin => AccountLoginChanged is not null;

    internal LoginNotice? LoginNoticeOf(string agent, string? key) => _loginNotices.GetValueOrDefault((agent, key ?? ""));

    internal void SetLoginNotice(string agent, string? key, LoginNotice? notice)
    {
        if (notice is null) _loginNotices.Remove((agent, key ?? ""));
        else _loginNotices[(agent, key ?? "")] = notice;
        AccountLoginChanged?.Invoke();
    }

    /// <summary>Why the account's levels are not current when a login may help; null when they are, or when it is another reason.</summary>
    internal QuotaReadStatus? LoginTroubleOf(string agent, string key)
    {
        if (!AsksForLimits(agent)) return null;
        var now = LimitsClock();
        var limits = LevelsOf(agent, key).AsOf(now);
        return LimitText.NotCurrent(limits, now).Length > 0 && limits.RefreshStatus is QuotaReadStatus.Authentication or QuotaReadStatus.Unavailable
            ? limits.RefreshStatus : null;
    }

    private AccountLimits LevelsOf(string agent, string key) =>
        AccountsEditor(agent) is { } editor ? SelectedLimits(editor, agent, key, includeFable: agent == "claude") : AgentLimitsOf(agent);

    /// <summary>When the account's levels were read (#786); null before any reading.</summary>
    internal DateTimeOffset? LevelsReadAt(string agent, string key) => LevelsOf(agent, key).At;

    /// <summary>Opens the login tab for an account by its key (its directory, empty for the default account).</summary>
    internal void LoginTo(string agent, string key, string name)
    {
        if (key.Length == 0) LoginDefaultAccount(agent, name);
        else if (AccountsEditor(agent)?.Rows.FirstOrDefault(r => r.Key == key)?.Account is { } account) LoginAccount(account);
    }
}
