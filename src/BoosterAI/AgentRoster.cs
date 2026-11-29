namespace BoosterAI;

/// <summary>
/// The open Agent list's roster (#326): each entry is wider and says what helps choose an agent, from what the app already knows
/// (no new reads): every quota window with its meter, remaining share and reset time; credits, spend or monthly credit limit
/// where the agent reports them; the login status of an agent with accounts; how many tabs use the account; a short line about
/// the agent; and a marker on the entry with the most quota left. Entries are grouped per agent: the first entry of an agent
/// carries the agent's header (<see cref="GroupStart"/>), its accounts follow. An agent that is not installed is listed dimmed;
/// choosing it opens its page in Settings instead of switching the tab (<see cref="Installed"/>).
/// </summary>
public sealed partial record AgentChoice
{
    /// <summary>The first entry of its agent: it shows the agent's header (icon, name, <see cref="About"/>).</summary>
    public bool GroupStart { get; init; }

    /// <summary>False for an agent that is not installed where the tabs run: dimmed, and choosing it opens Settings.</summary>
    public bool Installed { get; init; } = true;

    /// <summary>The account's login status (#192) for an agent with accounts; null for an agent without them (nothing is shown).</summary>
    public AccountLoginStatus? Login { get; init; }

    /// <summary>How many tabs use this agent and account now.</summary>
    public int TabCount { get; init; }

    /// <summary>The entry with the most quota left among the installed entries with a known level (at least two of them).</summary>
    public bool Best { get; init; }

    /// <summary>A Codex account's monthly credit limit (#297), "Krediter per månad: 1 200 av 5 000 använda · …"; empty otherwise.</summary>
    public string Monthly { get; init; } = "";

    public bool NotInstalled => !Installed;
    public string AgentName => Loc.Display("llm", Llm);

    /// <summary>"Moln · Kör en gång · /orkester": where the agent's model runs, Run once and how it takes the orchestra.</summary>
    public string About => AgentFacts.About(Llm);

    /// <summary>The line under the header: the account, its login status and its tabs; shown for every installed entry with any of them.</summary>
    public bool HasAccountLine => Installed && (ShowAccount || Login is not null || TabCount > 0);
    public bool HasLogin => Login is not null;
    public string LoginText => Login is null ? "" : Login.State == LoginState.LoggedIn ? Loc.Get("account.status.in") : Login.Text;
    public bool LoggedIn => Login?.State == LoginState.LoggedIn;
    public bool LoggedOut => Login?.State == LoginState.LoggedOut;
    public bool LoginUnknown => Login is { State: not (LoginState.LoggedIn or LoginState.LoggedOut) };
    /// <summary>"Inloggad som ada@example.com" in the tooltip; the line itself stays short.</summary>
    public string? LoginTip => Login?.Text;

    public string TabsText => TabCount == 0 ? Loc.Get("roster.tabs.none") : Loc.FormatCount("account.tabs", TabCount);
    public bool HasTabs => Installed;

    /// <summary>The quota windows (5 h, week, Fable, spend) with meter, remaining share and reset time; a window the agent lacks is left out.</summary>
    public IReadOnlyList<RosterRow> RosterRows => Installed && Limit is { } l ? l.Visible.Select(r => new RosterRow(r)).ToList() : [];
    public bool HasRosterRows => RosterRows.Count > 0;

    /// <summary>A limit-capable entry without a known level: "Plangräns: Okänd" (or "Troligen återställd"), the tooltip says why.</summary>
    public bool HasRosterNote => Installed && Limit is null && Note is not null;
    public string RosterNote => Note is null ? "" : Loc.Format("roster.limit.note", Note.Caption);

    /// <summary>Credits in use, Claude's spend limit in money and Codex's monthly credit limit, one line each, where known.</summary>
    public IReadOnlyList<string> RosterExtras
    {
        get
        {
            if (!Installed) return [];
            var lines = new List<string>();
            if (Limit is { CreditsText.Length: > 0 } c) lines.Add(c.CreditsText);
            if (Limit is { SpendText.Length: > 0 } s) lines.Add(s.SpendText);
            if (Monthly.Length > 0) lines.Add(Monthly);
            if (LimitStale.Length > 0) lines.Add(Loc.Format("roster.limit.stale", LimitStale));
            return lines;
        }
    }
    public bool HasRosterExtras => RosterExtras.Count > 0;

    /// <summary>
    /// What a screen reader reads for the entry: the agent and account, the marker, every window's remaining share and reset time
    /// (or why it is unknown), credits, login, tabs and the line about the agent; for an agent that is not installed, that choosing
    /// it opens Settings.
    /// </summary>
    public string RosterName
    {
        get
        {
            if (!Installed) return Loc.Format("roster.notInstalled.name", Name);
            var parts = new List<string> { Name };
            if (Best) parts.Add(Loc.Get("roster.best"));
            if (HasRosterRows) parts.AddRange(RosterRows.Select(r => r.Name));
            else if (HasRosterNote) parts.Add(RosterNote);
            parts.AddRange(RosterExtras);
            if (Login is not null) parts.Add(Login.Text);
            parts.Add(TabsText);
            parts.Add(About);
            return string.Join("; ", parts.Where(p => p.Length > 0));
        }
    }
}

/// <summary>One quota window in a roster entry: its label, meter, remaining share and reset time, coloured like the status column's meters.</summary>
public sealed record RosterRow(LimitRow Row)
{
    public string Label => Row.Label;
    public double Percent => Row.Known ? Row.Used : 0;
    public bool Warn => Row.Warn;
    public bool Credits => Row.Credits;
    public bool Unknown => !Row.Known;
    /// <summary>"63 % kvar", or "Okänd" / "Troligen återställd".</summary>
    public string Text => Row.RemainingText;
    public string Reset => Row.ResetText;
    public bool HasReset => Row.ResetText.Length > 0;
    public string Name => Row.Name;
}

/// <summary>What the roster says about each agent (#326): where its model runs, whether it has Run once, and how it takes the orchestra.</summary>
public static class AgentFacts
{
    /// <summary>The agents whose model can run on this computer (aider, Open Interpreter and OpenHands with a local model).</summary>
    public static bool CanRunLocally(string llm) => ModelSelection.Supports(llm);

    /// <summary>Only claude and codex call /orkester as a command; the others get an instruction to follow its files (#312).</summary>
    public static bool CallsOrchestra(string llm) => llm is "claude" or "codex";

    /// <summary>Run once (#255): every AI agent has a non-interactive start (claude/agy -p, codex exec, aider -m, interpreter exec, openhands --headless).</summary>
    public static bool HasRunOnce(string llm) => llm != Catalog.ShellOnly;

    public static string About(string llm)
    {
        if (llm == Catalog.ShellOnly) return Loc.Get("roster.about.shell");
        return string.Join(" · ", Loc.Get(CanRunLocally(llm) ? "roster.about.local" : "roster.about.cloud"),
            Loc.Get(HasRunOnce(llm) ? "roster.about.once" : "roster.about.noOnce"),
            Loc.Get(CallsOrchestra(llm) ? "roster.about.orchestra" : "roster.about.orchestraText"));
    }
}
