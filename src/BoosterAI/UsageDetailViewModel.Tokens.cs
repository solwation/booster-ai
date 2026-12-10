namespace BoosterAI;

public sealed partial class UsageDetailViewModel
{
    public AccountStatisticsViewModel? Tokens { get; private set; }
    public string TokenContextNote => Loc.Get(string.IsNullOrWhiteSpace(Tab.Model) || Tab.Model == Catalog.StandardModel
        ? "usage.detail.tokens.standard" : "usage.detail.tokens.context");

    private void CreateTokens()
    {
        var card = new ModelGaugeBox(Tab.Llm, Key, AccountText, []);
        Tokens = _owner.AccountStatistics(card, _sample).ForModel(Tab.Model);
        // Sample contexts and an unspecified model have no reader. Keep the empty state explicit.
        Tokens.SetReport(TokenReport.Without(TokenStatistics.Supports(Tab.Llm)
            ? TokenReportState.Available : TokenReportState.Unsupported), _owner.LimitsClock());
        Raise(nameof(Tokens));
        Raise(nameof(TokenContextNote));
        if (!_sample) _ = RefreshTokensAsync();
    }

    internal Task RefreshTokensAsync() => Tokens?.RefreshAsync() ?? Task.CompletedTask;

    internal void ShowSampleTokens()
    {
        if (Tokens is null) return;
        var now = _owner.LimitsClock();
        Tokens.SetReport(new(TokenReportState.Available,
            Enumerable.Range(0, 7).Select(day => new TokenReading(now.AddDays(-day).AddHours(-1), Tab.Model,
                null, 102_000 + day * 12_000, 16_000 + day * 2_500)).ToArray()), now);
    }
}
