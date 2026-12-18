namespace BoosterAI;

public sealed partial class AccountStatisticsViewModel
{
    /// <summary>A separate reader context: the advanced account page retains its all-model report and filters.</summary>
    internal AccountStatisticsViewModel ForModel(string model)
    {
        var explicitModel = !string.IsNullOrWhiteSpace(model) && model != Catalog.StandardModel;
        return new(_owner, _card, Account, _tabs, !explicitModel || _read is null ? null : async now =>
        {
            var report = await _read(now);
            return report with { Readings = report.Readings.Where(r => MatchesModel(r.Model, model)).ToArray() };
        }, _sample);
    }

    internal static bool MatchesModel(string? observed, string selected) => observed is not null
        && string.Equals(observed, selected, StringComparison.OrdinalIgnoreCase);
}
