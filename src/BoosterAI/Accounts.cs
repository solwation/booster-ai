using System.Globalization;
using System.Text;

namespace BoosterAI;

/// <summary>
/// An extra login for an agent (#186): its own configuration directory, passed to the agent through the agent's
/// environment variable (<see cref="Accounts.EnvVar"/>). The default account is implicit: it has no entry, sets no
/// variable and uses the agent's usual directory, so configs without accounts behave as before.
/// </summary>
public sealed record AgentAccount
{
    /// <summary>Stable id that <see cref="TabConfig.Account"/> refers to; never changes on rename.</summary>
    public string Id { get; set; } = "";
    /// <summary>The agent (claude, codex) the account belongs to.</summary>
    public string Agent { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Linux path of the configuration directory (inside WSL on Windows), normally <c>~/.claude-&lt;name&gt;</c>.</summary>
    public string Directory { get; set; } = "";
}

/// <summary>Which agents support separate accounts, and how a tab's chosen account reaches the agent.</summary>
public static class Accounts
{
    /// <summary>The environment variable that points an agent at another configuration directory; null when it has none.</summary>
    public static string? EnvVar(string llm) => llm switch
    {
        // https://code.claude.com/docs/en/settings#environment-variables
        "claude" => "CLAUDE_CONFIG_DIR",
        // https://github.com/openai/codex/blob/main/docs/config.md (CODEX_HOME)
        "codex" => "CODEX_HOME",
        // agy, aider, interpreter and openhands document no such variable: they only offer the default account.
        _ => null,
    };

    public static bool Supports(string llm) => EnvVar(llm) is not null;

    /// <summary>The agent's own directory, which the default account uses.</summary>
    public static string DefaultDirectory(string llm) => llm switch
    {
        "claude" => "~/.claude",
        "codex" => CodexConfig.Home,
        _ => "",
    };

    /// <summary>Whether BoosterAI can open a login tab for the agent (#785): also agy, which only has its default account.</summary>
    public static bool HasLogin(string llm) => llm is "claude" or "codex" or "agy";

    /// <summary>The agent's command that logs in to the account the variable points at.</summary>
    public static string LoginCommand(string llm) => llm switch
    {
        "claude" => "claude auth login",
        "codex" => "codex login",
        "agy" => "agy login",
        _ => throw new ArgumentException("The agent has no separate accounts.", nameof(llm)),
    };

    /// <summary>The default account's name: the user's own (#192) or the localized "Standard".</summary>
    public static string DefaultName(AppConfig cfg, string llm) =>
        cfg.DefaultAccountNames.TryGetValue(llm, out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : Loc.Get("account.default");

    /// <summary>True when the user named the default account; the name then also marks it where only a non-default login is called out.</summary>
    public static bool HasOwnDefaultName(AppConfig cfg, string llm) =>
        cfg.DefaultAccountNames.TryGetValue(llm, out var name) && !string.IsNullOrWhiteSpace(name);

    /// <summary>Stores the default account's name; blank (or the localized "Standard") clears it. True when something changed.</summary>
    public static bool SetDefaultName(AppConfig cfg, string llm, string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0 || trimmed == Loc.Get("account.default")) return cfg.DefaultAccountNames.Remove(llm);
        if (cfg.DefaultAccountNames.TryGetValue(llm, out var old) && old == trimmed) return false;
        cfg.DefaultAccountNames[llm] = trimmed;
        return true;
    }

    public static IReadOnlyList<AgentAccount> For(AppConfig cfg, string llm) =>
        Supports(llm) ? cfg.Accounts.Where(a => a.Agent == llm).ToList() : [];

    /// <summary>The tab's account; null for the default account and for an id that no longer exists or belongs to another agent.</summary>
    public static AgentAccount? Find(IEnumerable<AgentAccount> accounts, string llm, string? id) =>
        string.IsNullOrEmpty(id) || !Supports(llm) ? null : accounts.FirstOrDefault(a => a.Id == id && a.Agent == llm);

    /// <summary>
    /// The configuration directory a launch passes for <paramref name="tab"/>: null for the default account. An account
    /// that is missing (removed by hand) also gives null; <see cref="Launcher.Validate"/> then refuses the tab rather
    /// than starting it silently with the default login.
    /// </summary>
    public static string? DirectoryFor(AppConfig cfg, TabConfig tab) => Find(cfg.Accounts, tab.Llm, tab.Account)?.Directory;

    /// <summary>Fills in <see cref="TabConfig.AccountDirectory"/> for a launch, as the main window does through ToConfig.</summary>
    public static void Resolve(AppConfig cfg, IEnumerable<TabConfig> tabs)
    {
        foreach (var tab in tabs) tab.AccountDirectory = DirectoryFor(cfg, tab);
    }

    /// <summary>True when the tab asks for an account that a launch cannot use.</summary>
    public static bool IsMissing(TabConfig tab) => !string.IsNullOrEmpty(tab.Account) && Supports(tab.Llm) && tab.AccountDirectory is null;

    /// <summary>
    /// A directory is passed to bash quoted (<see cref="Launcher.Quote"/>); it must be absolute or under the home directory and
    /// may not contain what <see cref="Launcher.Validate"/> refuses in a project directory.
    /// </summary>
    public static bool IsValidDirectory(string dir) =>
        (dir.StartsWith("~/", StringComparison.Ordinal) && dir.Length > 2 || dir.StartsWith('/') && dir.Length > 1)
        && dir.IndexOfAny([';', '\n', '\r']) < 0;

    /// <summary>A bash word for <paramref name="dir"/>: <c>~/</c> stays unquoted so it expands to the home directory.</summary>
    public static string ShellPath(string dir) =>
        dir.StartsWith("~/", StringComparison.Ordinal) ? "~/" + Launcher.Quote(dir[2..]) : Launcher.Quote(dir);

    /// <summary>
    /// Bash that exports the account's variable in the tab's shell, so the agent, its update step and the shell left after it
    /// all use the account, and creates the directory (Codex refuses a missing CODEX_HOME). bs_acct remembers which variable
    /// BoosterAI set, so an in-place restart with the default account can take it back (<see cref="ResetCommand"/>).
    /// Ends in " &amp;&amp; " when not empty; no ';' or '"' (see <see cref="Launcher.TabScript"/>).
    /// </summary>
    public static string ExportCommand(TabConfig tab)
    {
        if (tab.AccountDirectory is not { } dir || EnvVar(tab.Llm) is not { } name) return "";
        var path = ShellPath(dir);
        return $"export {name}={path} && bs_acct={name} && mkdir -p {path} && ";
    }

    /// <summary>
    /// For an in-place restart: unsets the variable an earlier run in this shell exported (none on a fresh tab: it then only
    /// unsets bs_acct itself). It always succeeds, so it fits anywhere in an &amp;&amp; chain.
    /// </summary>
    public const string ResetCommand = "unset ${bs_acct:-bs_acct} bs_acct";

    /// <summary>Seconds the login tab waits before it closes after a successful login (#306); any key keeps it.</summary>
    public const int CloseCountdown = 5;

    /// <summary>The one-off tab of Settings → Login: the agent's login with the account's variable, then <see cref="LoginTail"/>.</summary>
    public static string LoginScript(AgentAccount account, string? marker = null)
    {
        var name = EnvVar(account.Agent) ?? throw new ArgumentException("The agent has no separate accounts.", nameof(account));
        var path = ShellPath(account.Directory);
        // Windows Terminal splits its command line on every ';', also inside quotes (see Launcher.TabScript).
        var note = $"BoosterAI: {account.Name} ({name}={account.Directory})".Replace(';', ',');
        return $"export {name}={path} && mkdir -p {path} && cd ~ && printf '%s\\n' {Launcher.Quote(note)} && {LoginTail(account.Agent, marker)}";
    }

    /// <summary>
    /// The one-off login tab for the default account (#193): the agent's own directory, so an inherited variable is taken
    /// away first (agy has none, #785); otherwise as <see cref="LoginScript(AgentAccount, string?)"/>.
    /// </summary>
    public static string DefaultLoginScript(string agent, string name, string? marker = null)
    {
        var clear = EnvVar(agent) is { } variable ? $"unset {variable} && " : "";
        var note = $"BoosterAI: {name} ({(DefaultDirectory(agent) is { Length: > 0 } directory ? directory : agent)})".Replace(';', ',');
        return $"{clear}cd ~ && printf '%s\\n' {Launcher.Quote(note)} && {LoginTail(agent, marker)}";
    }

    /// <summary>
    /// The login and what follows it (#306), as one &amp;&amp; / || chain (no ';', no '"', see <see cref="Launcher.TabScript"/>).
    /// bs_rc is the login's exit code. It goes to <paramref name="marker"/> (a path in WSL; BoosterAI watches it to re-check the
    /// account at once). On success the tab confirms and counts down <see cref="CloseCountdown"/> seconds, one read per second,
    /// then exits, which closes the tab (closeOnExit always); a key ends the countdown and keeps the shell. On failure the
    /// shell stays, with what to do. Every step before the last always succeeds, so each branch falls through to the next.
    /// </summary>
    internal static string LoginTail(string agent, string? marker)
    {
        static string Say(string text) => "printf '%s\\n' " + Launcher.Quote(text.Replace(';', ','));
        var wait = Enumerable.Range(0, CloseCountdown).Select(i =>
            "read -t 1 -n 1 -s -r -p " + Launcher.Quote(i == 0 ? Loc.Format("account.login.closing", CloseCountdown) + " " : (CloseCountdown - i) + " "));
        var write = marker is null ? "" : $"printf '%s\\n' $bs_rc > {Launcher.Quote(marker)} 2>/dev/null || true && ";
        return $"bs_rc=0 && {LoginCommand(agent)} || bs_rc=$? && {write}[ $bs_rc = 0 ] && {Say(Loc.Get("account.login.done"))}"
            + $" || {Say(Loc.Format("account.login.failed", LoginCommand(agent)))}"
            + $" && [ $bs_rc != 0 ] || {string.Join(" || ", wait)} || exit 0 && printf '\\n' && exec bash";
    }

    /// <summary>
    /// A new account for <paramref name="agent"/>: its id and directory come from the name (<c>~/.claude-work</c>) and stay
    /// the same when it is renamed; a number keeps them apart from existing accounts and the default directory.
    /// </summary>
    public static AgentAccount Create(IEnumerable<AgentAccount> existing, string agent, string name)
    {
        if (!Supports(agent)) throw new ArgumentException("The agent has no separate accounts.", nameof(agent));
        var taken = existing.SelectMany(a => new[] { a.Id, a.Directory }).ToHashSet(StringComparer.Ordinal);
        var slug = Slug(name);
        var id = $"{agent}-{slug}";
        for (var n = 2; taken.Contains(id) || taken.Contains($"~/.{id}"); n++) id = $"{agent}-{slug}-{n}";
        return new AgentAccount { Id = id, Agent = agent, Name = name.Trim(), Directory = $"~/.{id}" };
    }

    /// <summary>Lower-case ASCII letters, digits and single hyphens: "Jobb Åsa" becomes "jobb-asa"; nothing usable gives "account".</summary>
    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 24) break;
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "account" : slug;
    }

    /// <summary>The account's display name for <paramref name="tab"/>'s choice; the localized "Standard" for the default account.</summary>
    public static string DisplayName(AppConfig cfg, string llm, string? id) =>
        Find(cfg.Accounts, llm, id)?.Name ?? DefaultName(cfg, llm);
}
