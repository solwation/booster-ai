namespace BoosterAI;

/// <summary>
/// Cost rules for Claude's <c>--advisor</c> (#172): an advisor is only worth it as Opus or Fable beside a Sonnet
/// (or lower) worker; two expensive models side by side roughly doubles the token cost for no gain.
/// One place for the UI and <see cref="Launcher"/>, so a hand-edited config cannot bypass it. Since #303 one global choice
/// (<see cref="AppConfig.ClaudeAdvisor"/>) applies to every Claude tab; each launch copies it into <see cref="TabConfig.Advisor"/>.
/// </summary>
public static class AdvisorPolicy
{
    public enum Verdict { Off, Ok, NotAdvisorModel, ExpensiveWorker, UnknownWorker }

    public const string Disabled = "off";

    /// <summary>Old Standard/empty choices become explicitly disabled; chosen model IDs are preserved.</summary>
    public static string Normalize(string? advisor) => string.IsNullOrWhiteSpace(advisor)
        || advisor.Trim().Equals(Catalog.StandardModel, StringComparison.OrdinalIgnoreCase)
        || advisor.Trim().Equals(Disabled, StringComparison.OrdinalIgnoreCase) ? Disabled : advisor.Trim();

    /// <summary>The models the global setting offers (#303), as Claude's aliases; Off is the setting's checkbox.</summary>
    public static readonly IReadOnlyList<string> Models = ["opus", "fable"];

    /// <summary>The global setting's stored value: "opus" or "fable", anything else (missing, hand-edited, a full model id) Off.</summary>
    public static string NormalizeSetting(string? value) =>
        Models.FirstOrDefault(m => m.Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Disabled;

    /// <summary>
    /// The one-time migration from #180's per-project advisors (#303): Off unless some project has a valid advisor chosen and runs
    /// Claude itself or in a subtab (the only projects whose choice could reach a launch); then the model most of them use, Opus on a
    /// tie. A full id counts as its family (claude-fable-5-2 as Fable). Subtabs only carried their project's value, so they are not counted.
    /// </summary>
    public static string Migrate(IEnumerable<TabConfig> projects)
    {
        var chosen = projects
            .Where(p => p.Llm == "claude" || p.SubTabs.Any(s => s.Llm == "claude"))
            .Select(p => Normalize(p.Advisor))
            .Where(a => a != Disabled && Catalog.IsSafeModel(a) && IsAdvisorModel(a))
            .Select(a => Mentions(a, "fable") ? "fable" : "opus")
            .ToList();
        if (chosen.Count == 0) return Disabled;
        return chosen.Count(a => a == "fable") > chosen.Count(a => a == "opus") ? "fable" : "opus";
    }

    public static bool IsAdvisorModel(string model) => Mentions(model, "opus", "fable");

    /// <summary>True for Sonnet/Haiku, false for Opus/Fable, null when the model cannot be told (Standard, custom ids).</summary>
    public static bool? IsCheapWorker(string? model)
    {
        if (string.IsNullOrWhiteSpace(model) || model == Catalog.StandardModel) return null;
        if (Mentions(model, "opus", "fable")) return false;
        return Mentions(model, "sonnet", "haiku") ? true : null;
    }

    public static Verdict Evaluate(string llm, string? worker, string? advisor)
    {
        advisor = Normalize(advisor);
        if (llm != "claude" || advisor == Disabled) return Verdict.Off;
        if (!Catalog.IsSafeModel(advisor) || !IsAdvisorModel(advisor)) return Verdict.NotAdvisorModel;
        return IsCheapWorker(worker) switch { true => Verdict.Ok, false => Verdict.ExpensiveWorker, null => Verdict.UnknownWorker };
    }

    /// <summary>The advisor a launch actually passes: the chosen one when <see cref="Evaluate"/> allows it, otherwise Off.</summary>
    public static string Effective(string llm, string? worker, string? advisor) =>
        Evaluate(llm, worker, advisor) == Verdict.Ok ? Normalize(advisor) : Disabled;

    private static bool Mentions(string s, params string[] words) =>
        words.Any(w => s.Contains(w, StringComparison.OrdinalIgnoreCase));
}
