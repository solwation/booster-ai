using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// A model id split into its family and version (#779): <c>claude-opus-5-5</c> is family <c>claude-opus-#</c> version 5.5,
/// <c>gpt-6.1-sol</c> is <c>gpt-#-sol</c> 6.1 and <c>gemini-4-neon-high</c> is <c>gemini-#-neon-high</c> 4. The family keeps every
/// other part of the id, so a level suffix (-high) or another line (sonnet, flash) is never mixed up with this one.
/// </summary>
public sealed record ModelVersion(string Family, IReadOnlyList<int> Version)
{
    /// <summary>Positive when <paramref name="a"/> is newer; missing trailing parts count as 0 (6 equals 6.0).</summary>
    public static int Compare(IReadOnlyList<int> a, IReadOnlyList<int> b)
    {
        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            var d = (i < a.Count ? a[i] : 0).CompareTo(i < b.Count ? b[i] : 0);
            if (d != 0) return d;
        }
        return 0;
    }
}

/// <summary>A tab's saved choice as the upgrade check sees it.</summary>
public sealed record UpgradeTab(string Id, string Name, string Llm, string Model, bool Running = false);

/// <summary>Tabs of one agent that use <see cref="From"/>, for which the agent knows the newer <see cref="To"/> in the same family.</summary>
public sealed record ModelUpgradeOffer(string Llm, string From, string To, IReadOnlyList<UpgradeTab> Tabs)
{
    public string Key => Llm + "\n" + From + "\n" + To;
}

/// <summary>Finds tabs whose model has a newer successor in the same family and with the same agent (#779).</summary>
public static partial class ModelUpgrades
{
    // One version part: 1-3 digits, so a date such as 20251101 makes the id unparsable instead of a huge version.
    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3})*$")]
    private static partial Regex NumberPart();

    /// <summary>
    /// The id's family and version, or null for the agent's standard model and for ids without exactly one version: one
    /// dotted number (gpt-6.1-sol, gemini-3.8-flash) or a run of up to three plain numbers (claude-opus-5-5), never first.
    /// </summary>
    public static ModelVersion? Parse(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Trim() == Catalog.StandardModel) return null;
        var parts = id.Trim().ToLowerInvariant().Split('-');
        if (parts.Any(p => p.Length == 0)) return null;
        var start = -1;
        var end = -1;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!NumberPart().IsMatch(parts[i]))
            {
                if (parts[i].All(c => char.IsAsciiDigit(c) || c == '.')) return null; // a date or build number
                continue;
            }
            if (start < 0) start = end = i;
            else if (end == i - 1) end = i;
            else return null; // a second number elsewhere: which one is the version is unclear
        }
        if (start <= 0) return null;
        var run = parts[start..(end + 1)];
        if (run.Length > 3 || run.Length > 1 && run.Any(p => p.Contains('.'))) return null;
        if (!parts.Where((_, i) => i < start || i > end).Any(p => p.Any(char.IsAsciiLetter))) return null;
        var version = run.SelectMany(p => p.Split('.')).Select(int.Parse).ToArray();
        var family = string.Join('-', parts[..start].Append("#").Concat(parts[(end + 1)..]));
        return new ModelVersion(family, version);
    }

    /// <summary>The newest of <paramref name="known"/> in <paramref name="model"/>'s family that is newer than it; null when none.</summary>
    public static string? Successor(string model, IEnumerable<string> known)
    {
        if (Parse(model) is not { } current) return null;
        string? best = null;
        IReadOnlyList<int> bestVersion = current.Version;
        foreach (var id in known)
        {
            if (Parse(id) is not { } v || v.Family != current.Family) continue;
            if (ModelVersion.Compare(v.Version, bestVersion) <= 0) continue;
            best = id;
            bestVersion = v.Version;
        }
        return best;
    }

    /// <summary>
    /// The upgrades for <paramref name="tabs"/>, one per agent, old model and successor, in the order the tabs first use them.
    /// <paramref name="modelsFor"/> gives an agent's known models (<see cref="Catalog.ModelsFor"/>); offers whose
    /// <see cref="ModelUpgradeOffer.Key"/> is in <paramref name="skip"/> are left out.
    /// </summary>
    public static IReadOnlyList<ModelUpgradeOffer> Find(IEnumerable<UpgradeTab> tabs, Func<string, IReadOnlyList<string>> modelsFor,
        IReadOnlySet<string>? skip = null)
    {
        var offers = new List<(string Llm, string From, string To, List<UpgradeTab> Tabs)>();
        foreach (var tab in tabs)
        {
            if (tab.Llm == Catalog.ShellOnly || Parse(tab.Model) is null) continue;
            var model = tab.Model.Trim();
            var existing = offers.FindIndex(o => o.Llm == tab.Llm && o.From == model);
            if (existing >= 0) { offers[existing].Tabs.Add(tab); continue; }
            if (Successor(model, modelsFor(tab.Llm)) is not { } next) continue;
            offers.Add((tab.Llm, model, next, [tab]));
        }
        return [.. offers.Select(o => new ModelUpgradeOffer(o.Llm, o.From, o.To, o.Tabs)).Where(o => skip is null || !skip.Contains(o.Key))];
    }

    /// <summary>A model's name for the prompt: the CLI's own display name (#776) when it gave one, else the id.</summary>
    public static string DisplayName(string id) => Catalog.ModelName(id) ?? id;
}

/// <summary>One row of the upgrade bar: the question for one upgrade and the tabs it changes.</summary>
public sealed class ModelUpgradeRow(ModelUpgradeOffer offer)
{
    public ModelUpgradeOffer Offer { get; } = offer;
    public string Text { get; } = Loc.FormatCount("modelUpgrade.text", offer.Tabs.Count, ModelUpgrades.DisplayName(offer.From),
        Loc.Display("llm", offer.Llm), ModelUpgrades.DisplayName(offer.To));
    public string TabNames { get; } = Loc.Format("modelUpgrade.tabs", string.Join(", ", offer.Tabs.Select(t => t.Name.Trim())));
    /// <summary>Running tabs are not restarted: the new model applies from their next start.</summary>
    public string RunningText { get; } = offer.Tabs.Count(t => t.Running) is var n and > 0 ? Loc.FormatCount("modelUpgrade.running", n) : "";
    public bool HasRunning => RunningText.Length > 0;
    public string SwitchLabel { get; } = Loc.Format("modelUpgrade.switch", ModelUpgrades.DisplayName(offer.To));
    public string SwitchTip { get; } = Loc.FormatCount("modelUpgrade.switch.tip", offer.Tabs.Count, ModelUpgrades.DisplayName(offer.To));
}

/// <summary>
/// The bar that offers newer models (#779). Asked at every start and when the model lists change; "Inte nu" hides an offer
/// for the rest of this run only, so the next start asks again. Nothing changes without a click.
/// </summary>
public sealed class ModelUpgradeViewModel : Observable
{
    private readonly HashSet<string> _later = [];
    public ObservableCollection<ModelUpgradeRow> Items { get; } = [];
    public bool IsVisible => Items.Count > 0;

    internal void Show(IEnumerable<UpgradeTab> tabs, Func<string, IReadOnlyList<string>> modelsFor)
    {
        var offers = ModelUpgrades.Find(tabs, modelsFor, _later);
        // Unchanged offers keep their rows, so a recheck after a model list refresh does not redraw the bar.
        if (offers.Select(o => o.Key).SequenceEqual(Items.Select(r => r.Offer.Key))
            && offers.Zip(Items).All(p => p.First.Tabs.SequenceEqual(p.Second.Offer.Tabs))) return;
        Items.Clear();
        foreach (var offer in offers) Items.Add(new ModelUpgradeRow(offer));
        Raise(nameof(IsVisible));
    }

    internal void Later(ModelUpgradeRow row)
    {
        _later.Add(row.Offer.Key);
        Remove(row);
    }

    internal void Remove(ModelUpgradeRow row)
    {
        Items.Remove(row);
        Raise(nameof(IsVisible));
    }
}
