using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

/// <summary>
/// #294: credit balances and money amounts. Codex's balance is in credits (never converted); Claude's spend limit is in dollars and
/// also shown in the chosen currency at the ECB rate, with the rate's date, and only in the original currency without a rate.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class MoneyTests : IDisposable
{
    private const string Nbsp = " ";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly ExchangeRates Rates = new(new DateOnly(2026, 11, 27),
        new Dictionary<string, decimal> { ["USD"] = 1.05m, ["SEK"] = 11.10m, ["NOK"] = 11.70m });
    private readonly string _language = Loc.Language;
    private readonly string _currency = Money.Currency;
    private readonly ExchangeRates? _rates = Money.Rates;
    private readonly string _root = Directory.CreateTempSubdirectory("bs-money").FullName;

    public MoneyTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Money.Currency = _currency;
        Money.Rates = _rates;
        Directory.Delete(_root, recursive: true);
    }

    private const string EcbXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <gesmes:Envelope xmlns:gesmes="http://www.gesmes.org/xml/2002-08-01" xmlns="http://www.ecb.int/vocabulary/2002-08-01/eurofxref">
          <gesmes:subject>Reference rates</gesmes:subject>
          <Cube>
            <Cube time='2026-11-27'>
              <Cube currency='USD' rate='1.0500'/>
              <Cube currency='SEK' rate='11.1000'/>
              <Cube currency='XXX' rate='-1'/>
            </Cube>
          </Cube>
        </gesmes:Envelope>
        """;

    [Fact]
    public void EcbXmlIsParsedAndConvertsAcrossTheEuro()
    {
        var rates = ExchangeRates.ParseEcb(EcbXml)!;
        Assert.Equal(new DateOnly(2026, 11, 27), rates.Date);
        Assert.Equal(["SEK", "USD"], rates.PerEuro.Keys.Order());
        Assert.Equal(131.09m, Math.Round(rates.Convert(12.40m, "USD", "SEK")!.Value, 2));
        Assert.Equal(11.81m, Math.Round(rates.Convert(12.40m, "USD", "EUR")!.Value, 2));
        Assert.Equal(12.40m, rates.Convert(12.40m, "USD", "USD"));
        // A missing rate gives no amount, never a guess.
        Assert.Null(rates.Convert(12.40m, "USD", "NOK"));
        Assert.Null(ExchangeRates.ParseEcb("<not xml"));
        Assert.Null(ExchangeRates.ParseEcb("<Cube><Cube time='2026-11-27'/></Cube>"));
        Assert.Null(ExchangeRates.ParseEcb(""));
    }

    [Fact]
    public void AmountsAreFormattedInSwedishAndEnglishWithTheRateDate()
    {
        Assert.Equal("12,40 $ (≈ 131 kr, kurs 27 nov)", Money.Format(12.40m, "USD", "SEK", Rates));
        Assert.Equal("12,40 $ (≈ 11,81 €, kurs 27 nov)", Money.Format(12.40m, "USD", "EUR", Rates));
        Assert.Equal("12,40 $ av 50,00 $ (≈ 131 kr av 529 kr, kurs 27 nov)", Money.Of(12.40m, 50m, "USD", "SEK", Rates));
        Assert.Equal("1" + Nbsp + "250,50 $", Money.Format(1250.5m, "USD", "USD", Rates));
        Assert.Equal("1 $ ≈ 10,57 kr (ECB:s referenskurs 27 nov)", Money.RateText("SEK", Rates));
        Loc.Use("en");
        Assert.Equal("$12.40 (≈ SEK 131, rate 27 Nov)", Money.Format(12.40m, "USD", "SEK", Rates));
        Assert.Equal("$12.40 of $50.00 (≈ SEK 131 of SEK 529, rate 27 Nov)", Money.Of(12.40m, 50m, "USD", "SEK", Rates));
        Assert.Equal("$1,250.50", Money.Format(1250.5m, "USD", "USD", Rates));
        Assert.Equal("$1 ≈ SEK 10.57 (ECB reference rate 27 Nov)", Money.RateText("SEK", Rates));
    }

    [Fact]
    public void WithoutConversionOrRateOnlyTheOriginalAmountIsShown()
    {
        Assert.Equal("12,40 $", Money.Format(12.40m, "USD", "USD", Rates)); // the default: no conversion
        Assert.Equal("12,40 $", Money.Format(12.40m, "USD", "SEK", null)); // offline, no rate cached
        Assert.Equal("12,40 $", Money.Format(12.40m, "USD", "GBP", Rates)); // no rate for the currency
        Assert.Equal("12,40 $", Money.Format(12.40m, "USD", "nonsense", Rates)); // an unknown setting is USD
        Assert.Equal("12,40 $ av 50,00 $", Money.Of(12.40m, 50m, "USD", "DKK", Rates));
        Assert.Equal("", Money.RateText("USD", Rates));
        Assert.Equal("", Money.RateText("SEK", null));
        Assert.Equal("USD", Currencies.Normalize(null));
        Assert.Equal("SEK", Currencies.Normalize("sek"));
    }

    [Fact]
    public void CodexBalanceIsCreditsNeverMoneyAndAnUnknownOneIsNotAnAmount()
    {
        Money.Currency = "SEK";
        Money.Rates = Rates;
        Assert.Equal("Krediter: 1" + Nbsp + "250", LimitText.Credits(new LimitCredits(true, false, "1250")));
        Assert.Equal("Krediter: 12,5", LimitText.Credits(new LimitCredits(true, false, "12.5")));
        // Like Codex's own status: a missing, empty, zero or non-numeric balance says nothing about the amount.
        foreach (var unknown in new string?[] { null, "", "0", "abc", "-3" })
            Assert.Equal("Krediter: okänt antal", LimitText.Credits(new LimitCredits(true, false, unknown)));
        var week = new AccountLimits(null, new LimitWindow(100, Now.AddDays(3), 10080), new LimitCredits(true, false, "1250"), Now.AddMinutes(-2)) { SessionAbsent = true };
        var limit = LimitIndicator.For(week, Now)!;
        Assert.Equal("Använder krediter · Krediter: 1" + Nbsp + "250", limit.CreditsText);
        Assert.DoesNotContain("kr,", limit.Tip);
        Assert.DoesNotContain("$", limit.Tip);
        Loc.Use("en");
        Assert.Equal("Credits: 1,250", LimitText.Credits(new LimitCredits(true, false, "1250")));
        Assert.Equal("Credits: unknown amount", LimitText.Credits(new LimitCredits(true, false, null)));
    }

    [Fact]
    public void ClaudesSpendLimitIsARowWithAmountsAfterTheWindows()
    {
        Money.Currency = "SEK";
        Money.Rates = Rates;
        var limits = new AccountLimits(new LimitWindow(37, Now.AddHours(3), 300), new LimitWindow(62, Now.AddDays(3), 10080), null, Now.AddMinutes(-5))
            { Spend = new LimitSpend(24.8, Now.AddDays(3), 12.40m, 50m, "monthly") };
        var limit = LimitIndicator.For(limits, Now)!;
        Assert.Equal(3, limit.Rows.Count);
        Assert.Equal("5 h", limit.Rows[0].Label); // the two meters under the agent keep their windows
        Assert.Equal("Vecka", limit.Rows[1].Label);
        var spend = limit.Rows[2];
        Assert.Equal("Utgiftsgräns", spend.Label);
        Assert.Equal("75 % kvar", spend.RemainingText);
        Assert.Equal("25 % använt", spend.UsedText); // the amounts are too long for the popup's row: their own line
        Assert.Equal("Utgiftsgräns: 12,40 $ av 50,00 $ (≈ 131 kr av 529 kr, kurs 27 nov)", limit.SpendText);
        Assert.Contains("12,40 $ av 50,00 $", spend.Name);
        Assert.Contains("Utgiftsgräns: 12,40 $ av 50,00 $ (≈ 131 kr av 529 kr, kurs 27 nov) · återställs", limit.Tip);
        Assert.Equal(62, limit.Percent); // the higher window still leads

        // Only the share known: the share, no amount; a spend cap alone still gives an indicator.
        var share = new AccountLimits(null, null, null, Now) { Spend = new LimitSpend(91, Now.AddDays(1)) };
        var only = LimitIndicator.For(share, Now)!;
        Assert.Equal("9 % kvar", only.RemainingCaption);
        Assert.True(only.Warn);
        Assert.Equal("91 % använt", only.Rows.Single(r => r.Label == "Utgiftsgräns").UsedText);
        Assert.Equal("", only.SpendText);
        // A spend limit past its reset is dropped like a window.
        Assert.Null(LimitIndicator.For(new AccountLimits(null, null, null, Now) { Spend = new LimitSpend(50, Now.AddMinutes(-1)) }, Now));
    }

    [Fact]
    public void TheReaderParsesTheSpendLimitAndIgnoresALoneOrBadAmount()
    {
        static AccountLimits Read(string spend) => AccountLimitsProbe.Parse("claude", AccountLimitsProbe.Marker + "{\"at\":1795860000,\"spend_limit\":" + spend + "}");
        var at = Now.AddDays(2).ToUnixTimeSeconds();
        Assert.Equal(new LimitSpend(24.8, DateTimeOffset.FromUnixTimeSeconds(at), 12.4m, 50m, "monthly"),
            Read($"{{\"used\":24.8,\"resets_at\":{at},\"used_usd\":12.4,\"limit_usd\":50,\"period\":\"monthly\"}}").Spend);
        Assert.Equal(new LimitSpend(24.8, null), Read("{\"used\":24.8,\"used_usd\":12.4}").Spend);
        Assert.Equal(new LimitSpend(24.8, null), Read("{\"used\":24.8,\"used_usd\":-1,\"limit_usd\":50}").Spend);
        Assert.Null(Read("{\"used\":\"x\"}").Spend);
        Assert.Null(Read("null").Spend);
    }

    private sealed class FakeSource(Func<ExchangeRates?> answer) : IExchangeRateSource
    {
        public int Calls;
        public Task<ExchangeRates?> FetchAsync(CancellationToken cancel) { Calls++; return Task.FromResult(answer()); }
    }

    [Fact]
    public async Task RatesAreFetchedOnlyForAnotherCurrencyAtMostDailyAndCached()
    {
        var clock = Now;
        var file = Path.Combine(_root, "exchange-rates.json");
        var source = new FakeSource(() => Rates);
        var service = new ExchangeRateService(source, file, () => clock);
        var changed = 0;

        await service.RefreshAsync("USD", () => changed++);
        Assert.Equal(0, source.Calls); // USD needs no rate: nothing is fetched
        Assert.Null(service.Rates);

        await service.RefreshAsync("SEK", () => changed++);
        Assert.Equal((1, 1), (source.Calls, changed));
        Assert.Equal(Rates.Date, service.Rates!.Date);
        clock = clock.AddHours(23);
        await service.RefreshAsync("SEK");
        Assert.Equal(1, source.Calls); // cached for a day

        // A new run reads the cache file without the network.
        var offline = new ExchangeRateService(new FakeSource(() => null), file, () => clock);
        Assert.Equal(Rates.PerEuro["SEK"], offline.Rates!.PerEuro["SEK"]);

        // A day later the fetch fails: the cached rates stay, and the next try waits an hour.
        clock = clock.AddHours(2);
        var failing = new FakeSource(() => null);
        var later = new ExchangeRateService(failing, file, () => clock);
        await later.RefreshAsync("SEK");
        await later.RefreshAsync("SEK");
        Assert.Equal(1, failing.Calls);
        Assert.Equal(Rates.Date, later.Rates!.Date);
        clock = clock.AddMinutes(61);
        await later.RefreshAsync("SEK");
        Assert.Equal(2, failing.Calls);

        // A broken cache is no rate at all.
        File.WriteAllText(file, "{broken");
        Assert.Null(new ExchangeRateService(null, file, () => clock).Rates);
    }

    [Fact]
    public void TheSettingIsSavedAndUsdIsTheDefault()
    {
        Assert.Equal("USD", new AppConfig().Currency);
        var vm = new MainViewModel(new AppConfig());
        Assert.Equal("USD", vm.SelectedCurrency.Code);
        Assert.Equal("USD (ingen omräkning)", vm.SelectedCurrency.Label);
        Assert.False(vm.CurrencyNoRate);
        vm.Rates.Set(Rates);
        vm.SelectedCurrency = vm.CurrencyChoices.Single(c => c.Code == "SEK");
        Assert.Equal("SEK", Money.Currency);
        Assert.Equal("1 $ ≈ 10,57 kr (ECB:s referenskurs 27 nov)", vm.CurrencyRateText);
        vm.Rates.Set(null);
        vm.ApplyCurrency();
        Assert.True(vm.CurrencyNoRate);
        Assert.Equal("12,40 $", Money.Format(12.40m, "USD"));
    }

    /// <summary>#305: the picker lives once on General, not on the agents' Accounts pages, and changing it there converts the amounts shown on an Accounts page.</summary>
    [Fact]
    public void ThePickerIsOnGeneralOnlyAndChangesTheAmountsOnTheAccountsPage()
    {
        var previous = Loc.Language;
        try
        {
            var (general, claudeAccounts, codexAccounts, before, after) = BoosterAI.Tests.UiSession.Run(() =>
            {
                Loc.Use("sv");
                var vm = new MainViewModel(new AppConfig());
                vm.ShowSampleAgents(localClisMissing: false, codexConfigMismatch: false);
                var w = new SettingsWindow(vm) { Width = 920, Height = 800 };
                w.Show();
                Dispatcher.UIThread.RunJobs();
                try
                {
                    int Pickers() => w.GetVisualDescendants().OfType<ComboBox>()
                        .Count(c => c.IsEffectivelyVisible && AutomationProperties.GetName(c) == Loc.Get("account.currency"));
                    void Settle() { Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
                    string? Spend() => w.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(t => t.IsEffectivelyVisible && t.Text is { } x && x.Contains("12,40"))?.Text;

                    w.SelectedTabIndex = 1; Settle();
                    var onGeneral = Pickers();

                    w.SelectedTabIndex = 4;
                    vm.ShowSampleBalance();
                    var counts = new List<int>();
                    foreach (var cli in new[] { "claude", "codex" })
                    {
                        w.SelectedAgentCli = cli;
                        vm.Setup.SelectedAgent!.Section = 3;
                        vm.Setup.SelectedAgent.Accounts?.ShowSampleLimits(cli);
                        Settle();
                        counts.Add(Pickers());
                    }
                    w.SelectedAgentCli = "claude";
                    vm.Setup.SelectedAgent!.Section = 3;
                    vm.ShowSampleBalance();
                    Settle();
                    var usd = Spend();
                    vm.SelectedCurrency = vm.CurrencyChoices.Single(c => c.Code == "SEK");
                    Settle();
                    return (onGeneral, counts[0], counts[1], usd, Spend());
                }
                finally { w.Close(); }
            });
            Assert.Equal(1, general);
            Assert.Equal(0, claudeAccounts);
            Assert.Equal(0, codexAccounts);
            Assert.NotNull(before);
            Assert.DoesNotContain("kr", before);
            Assert.Contains("kr", after);
        }
        finally { Loc.Use(previous); Money.Currency = "USD"; }
    }
}
