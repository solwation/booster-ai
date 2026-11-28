namespace BoosterAI;

/// <summary>One choice in the currency setting (#294): "USD (ingen omräkning)", "SEK – svenska kronor", ...</summary>
public sealed record CurrencyChoice(string Code)
{
    public string Label => Loc.Get("currency." + Code);
}

/// <summary>
/// The currency setting on the Accounts pages (#294) and the rates behind it. Choosing a currency other than USD fetches the ECB's
/// rates (at most daily, <see cref="ExchangeRateService"/>); every amount on the Accounts page, in the status popup and in the Agent
/// box's tooltip then follows through <see cref="Money"/>. Tests and screenshots keep an offline service and never fetch.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Offline until the real app starts its background checks (<see cref="StartSetupChecks"/>).</summary>
    internal ExchangeRateService Rates { get; set; } = ExchangeRateService.Offline();

    public IReadOnlyList<CurrencyChoice> CurrencyChoices { get; } = [.. Currencies.All.Select(c => new CurrencyChoice(c))];

    public CurrencyChoice SelectedCurrency
    {
        get => CurrencyChoices.First(c => c.Code == Currencies.Normalize(_cfg.Currency));
        set
        {
            if (value is null || value.Code == Currencies.Normalize(_cfg.Currency)) return;
            _cfg.Currency = value.Code;
            ApplyCurrency();
            Save();
            MoneyChanged();
            _ = RefreshRatesAsync();
        }
    }

    /// <summary>"1 $ ≈ 10,58 kr (ECB:s referenskurs 27 nov)" beside the setting; empty with USD or without a rate.</summary>
    public string CurrencyRateText => Money.RateText(Money.Currency, Money.Rates);
    public bool HasCurrencyRateText => CurrencyRateText.Length > 0;

    /// <summary>Another currency is chosen but no rate is at hand yet (offline, or the first fetch is still running).</summary>
    public bool CurrencyNoRate => Money.Currency != Currencies.Usd && !HasCurrencyRateText;

    /// <summary>Hands the chosen currency and the rates at hand to <see cref="Money"/>.</summary>
    internal void ApplyCurrency()
    {
        Money.Currency = Currencies.Normalize(_cfg.Currency);
        Money.Rates = Rates.Rates;
    }

    /// <summary>Fetches the rates when they are due (#294); new rates redraw the amounts. Never with USD, never in tests.</summary>
    internal Task RefreshRatesAsync() => Rates.RefreshAsync(_cfg.Currency, () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        ApplyCurrency();
        MoneyChanged();
    }));

    /// <summary>The currency or the rates changed: the setting's rate text, the Accounts rows and the tabs' Agent boxes and popups follow.</summary>
    internal void MoneyChanged()
    {
        foreach (var n in new[] { nameof(SelectedCurrency), nameof(CurrencyRateText), nameof(HasCurrencyRateText), nameof(CurrencyNoRate) }) Raise(n);
        lock (_limitSignatureLock) _limitSignature.Clear();
        foreach (var cli in Catalog.Llms.Where(Accounts.Supports))
            if (AccountsEditor(cli) is { } editor) foreach (var row in editor.Rows) row.RefreshLimits();
        foreach (var cli in Catalog.Llms.Where(AccountLimitsProbe.Supports)) AccountLimitsChanged(cli);
    }

    /// <summary>
    /// Screenshots (--fake-balance, #294): invented amounts and rates, no network. Codex's default account has used up its week and
    /// works on credits with a known balance of 1 250 credits and a monthly credit limit (#297) with 1 200 of 5 000 used; Claude's default account has a spend limit of $50 with $12.40 used.
    /// The rates are fixed (1 EUR = 1.05 USD = 11.10 SEK = 11.70 NOK = 7.46 DKK = 0.83 GBP, dated the day before).
    /// </summary>
    internal void ShowSampleBalance()
    {
        var now = LimitsClock();
        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset);
        Rates.Set(new ExchangeRates(DateOnly.FromDateTime(now.Date.AddDays(-1)),
            new Dictionary<string, decimal> { ["USD"] = 1.05m, ["SEK"] = 11.10m, ["NOK"] = 11.70m, ["DKK"] = 7.46m, ["GBP"] = 0.83m }));
        ApplyCurrency();
        AccountsEditor("codex")?.SetSampleLimits("codex", new AccountLimits(null, new LimitWindow(100, hour.AddDays(2).AddHours(5), 10080),
            new LimitCredits(true, false, "1250"), hour.AddMinutes(-3)) { SessionAbsent = true });
        AccountsEditor("claude")?.SetSampleLimits("claude", new AccountLimits(new LimitWindow(37, hour.AddHours(3).AddMinutes(20), 300),
            new LimitWindow(62, hour.AddDays(3).AddHours(2), 10080), null, hour.AddMinutes(-6))
            { Spend = new LimitSpend(24.8, new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset).AddMonths(1), 12.40m, 50m, "monthly") });
        // #297: the codex account's workspace also has a monthly credit limit (invented: 1,200 of 5,000 credits used).
        AccountsEditor("codex")?.SetSampleMonthly(new MonthlyCredits(5000m, 1200m, 24, new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset).AddMonths(1)));
        MoneyChanged();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }
}
