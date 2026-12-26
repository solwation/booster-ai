namespace BoosterAI;

public sealed partial class MainViewModel
{
    /// <summary>The offer of newer models for tabs on an older one of the same family (#779).</summary>
    public ModelUpgradeViewModel ModelUpgrade { get; } = new();

    /// <summary>
    /// Compares every tab's saved model with the agent's known ones (built-in and discovered, #776) and shows one row per
    /// upgrade. Runs at start and whenever the model lists change. Tabs waiting on an automatic switch are left alone.
    /// </summary>
    public void CheckModelUpgrades() =>
        ModelUpgrade.Show(Tabs.Where(t => t.PendingSwitch is null)
            .Select(t => new UpgradeTab(t.Id, t.Name, t.Llm, t.Model, t.IsAlive)), Catalog.ModelsFor);

    /// <summary>
    /// Switch on an upgrade row: every tab still on the old model of that agent gets the new one and the config is saved.
    /// A tab that runs keeps its CLI; the new model applies from its next start (its row then offers a restart).
    /// </summary>
    public void ApplyModelUpgrade(ModelUpgradeRow row)
    {
        var offer = row.Offer;
        var ids = offer.Tabs.Select(t => t.Id).ToHashSet();
        var changed = Tabs.Where(t => ids.Contains(t.Id) && t.Llm == offer.Llm && t.Model.Trim() == offer.From).ToList();
        foreach (var tab in changed) tab.Model = offer.To;
        ModelUpgrade.Remove(row);
        if (changed.Count == 0) return;
        Save();
        ShowStatus(Loc.FormatCount("modelUpgrade.done", changed.Count, ModelUpgrades.DisplayName(offer.To)));
    }

    public void PostponeModelUpgrade(ModelUpgradeRow row) => ModelUpgrade.Later(row);

    public bool ModelUpgradePrimary => PrimaryBanner == PrimaryBanner.ModelUpgrade;
}
