using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace BoosterAI;

/// <summary>
/// The currencies an amount can be shown in (#294). <see cref="Usd"/> is the default and means no conversion: amounts stay in
/// the currency the agent reported. Every other choice converts at the ECB reference rate (<see cref="ExchangeRates"/>).
/// </summary>
public static class Currencies
{
    public const string Usd = "USD";
    public static readonly IReadOnlyList<string> All = [Usd, "SEK", "EUR", "NOK", "DKK", "GBP"];

    /// <summary>A stored value as one of <see cref="All"/>; anything else (an old or hand-edited config) is <see cref="Usd"/>.</summary>
    public static string Normalize(string? code) => All.FirstOrDefault(c => string.Equals(c, code?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Usd;
}

/// <summary>
/// One day's euro reference rates (#294): how many units of a currency one euro buys, as the ECB publishes them (EUR itself is 1).
/// <see cref="Date"/> is the ECB's reference date, shown beside every converted amount.
/// </summary>
public sealed record ExchangeRates(DateOnly Date, IReadOnlyDictionary<string, decimal> PerEuro)
{
    /// <summary><paramref name="amount"/> in <paramref name="from"/> as <paramref name="to"/>; null when either rate is missing.</summary>
    public decimal? Convert(decimal amount, string from, string to)
    {
        if (from == to) return amount;
        if (Rate(from) is not { } f || Rate(to) is not { } t) return null;
        return amount / f * t;
    }

    private decimal? Rate(string code) => code == "EUR" ? 1m : PerEuro.TryGetValue(code, out var r) && r > 0 ? r : null;

    /// <summary>
    /// The ECB's daily XML (<c>eurofxref-daily.xml</c>): a <c>Cube time="…"</c> with one <c>Cube currency rate</c> per currency.
    /// Null for anything else; only well-formed positive rates are kept.
    /// </summary>
    public static ExchangeRates? ParseEcb(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > 256 * 1024) return null;
        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var day = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Cube" && e.Attribute("time") is not null);
            if (day is null || !DateOnly.TryParseExact(day.Attribute("time")!.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return null;
            var rates = new Dictionary<string, decimal>();
            foreach (var cube in day.Elements().Where(e => e.Name.LocalName == "Cube"))
                if (cube.Attribute("currency")?.Value is { Length: 3 } code
                    && decimal.TryParse(cube.Attribute("rate")?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) && rate > 0)
                    rates[code.ToUpperInvariant()] = rate;
            return rates.Count == 0 ? null : new ExchangeRates(date, rates);
        }
        catch (System.Xml.XmlException) { return null; }
    }

    /// <summary>The cache file's JSON: <c>{"date":"2026-11-27","fetched":"…","rates":{"USD":1.05,…}}</c>.</summary>
    internal string ToJson(DateTimeOffset fetched)
    {
        var rates = new JsonObject();
        foreach (var (currency, rate) in PerEuro) rates[currency] = rate;
        return new JsonObject
        {
            ["date"] = Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["fetched"] = fetched.ToString("O", CultureInfo.InvariantCulture),
            ["rates"] = rates,
        }.ToJsonString();
    }

    /// <summary>Reads <see cref="ToJson"/>; null (and no fetch time) for a missing or broken cache.</summary>
    internal static (ExchangeRates? Rates, DateTimeOffset? Fetched) FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("date", out var d) || d.ValueKind != JsonValueKind.String
                || !DateOnly.TryParseExact(d.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || !root.TryGetProperty("rates", out var r) || r.ValueKind != JsonValueKind.Object) return (null, null);
            var rates = new Dictionary<string, decimal>();
            foreach (var p in r.EnumerateObject())
                if (p.Name.Length == 3 && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDecimal(out var v) && v > 0) rates[p.Name] = v;
            DateTimeOffset? fetched = root.TryGetProperty("fetched", out var f) && f.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(f.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
            return rates.Count == 0 ? (null, null) : (new ExchangeRates(date, rates), fetched);
        }
        catch (JsonException) { return (null, null); }
    }
}

/// <summary>Where the day's rates come from (#294); behind an interface so tests and screenshots never touch the network.</summary>
public interface IExchangeRateSource
{
    /// <summary>The current rates, or null when they cannot be had (offline, timeout, a bad answer).</summary>
    Task<ExchangeRates?> FetchAsync(CancellationToken cancel);
}

/// <summary>
/// The ECB's public daily reference rates: one keyless GET of a static XML file. Nothing about the user or their accounts is sent;
/// the request carries only the app's usual <c>BoosterAI/&lt;version&gt;</c> user agent (<see cref="UpdateClient.CreateHttp"/>).
/// </summary>
public sealed class EcbRateSource(HttpClient http) : IExchangeRateSource
{
    public const string Url = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml";

    public async Task<ExchangeRates?> FetchAsync(CancellationToken cancel)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await http.GetAsync(Url, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return ExchangeRates.ParseEcb(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { return null; }
    }
}

/// <summary>
/// The rates in use (#294): the last ones fetched, kept in a cache file next to the config, and fetched again at most once a day and
/// only while a currency other than USD is chosen (USD needs no rate, so nothing is fetched at all). A failed fetch keeps the cached
/// rates and waits <see cref="RetryAfter"/> before trying again; without any rate, amounts stay in the agent's own currency.
/// </summary>
public sealed class ExchangeRateService(IExchangeRateSource? source, string? cacheFile, Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    private readonly object _lock = new();
    private bool _loaded;
    private ExchangeRates? _rates;
    private DateTimeOffset? _fetched;
    private DateTimeOffset _lastTry = DateTimeOffset.MinValue;
    private Task? _running;

    /// <summary>No source and no cache: tests and screenshots, unless they set rates themselves.</summary>
    public static ExchangeRateService Offline() => new(null, null, () => DateTimeOffset.Now);

    public static ExchangeRateService ForApp() =>
        new(new EcbRateSource(UpdateClient.CreateHttp()), ConfigStore.FileNextToConfig("exchange-rates.json"), () => DateTimeOffset.Now);

    /// <summary>The rates at hand (the cache's until a fetch succeeds); null when none were ever had.</summary>
    public ExchangeRates? Rates
    {
        get { Load(); lock (_lock) return _rates; }
    }

    /// <summary>Screenshots and tests: these rates, as if fetched now.</summary>
    internal void Set(ExchangeRates? rates)
    {
        lock (_lock) { _loaded = true; _rates = rates; _fetched = rates is null ? null : clock(); }
    }

    /// <summary>
    /// Fetches the rates when <paramref name="currency"/> needs them and the cache is older than <see cref="MaxAge"/>; at most one
    /// fetch runs at a time. <paramref name="changed"/> runs (off the UI thread) after new rates arrived. Returns the running fetch.
    /// </summary>
    public Task RefreshAsync(string currency, Action? changed = null)
    {
        if (source is null || Currencies.Normalize(currency) == Currencies.Usd) return Task.CompletedTask;
        Load();
        var now = clock();
        lock (_lock)
        {
            if (_running is { IsCompleted: false } running) return running;
            if (_rates is not null && _fetched is { } at && now - at < MaxAge && at <= now) return Task.CompletedTask;
            if (now - _lastTry < RetryAfter && _lastTry <= now) return Task.CompletedTask;
            _lastTry = now;
            return _running = Fetch(changed);
        }
    }

    private async Task Fetch(Action? changed)
    {
        ExchangeRates? fresh;
        try { fresh = await source!.FetchAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { fresh = null; }
        if (fresh is null) return;
        var now = clock();
        lock (_lock) { _rates = fresh; _fetched = now; }
        Save(fresh.ToJson(now));
        changed?.Invoke();
    }

    private void Load()
    {
        lock (_lock)
        {
            if (_loaded) return;
            _loaded = true;
        }
        if (cacheFile is null) return;
        string? json = null;
        try { if (File.Exists(cacheFile)) json = File.ReadAllText(cacheFile); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var (rates, fetched) = ExchangeRates.FromJson(json);
        lock (_lock)
        {
            if (_rates is not null) return;
            _rates = rates;
            _fetched = fetched;
        }
    }

    private void Save(string json)
    {
        if (cacheFile is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            var tmp = cacheFile + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, cacheFile, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Formats a money amount the agent reported (#294) in the UI language, with the chosen currency beside it as an approximation:
/// "12,40 $ (≈ 131 kr, kurs 27 nov)" / "$12.40 (≈ SEK 131, rate 27 Nov)". With USD chosen, the currency the amount already has, or
/// no rate for it, only the original amount is shown; an amount is never invented. <see cref="Currency"/> and <see cref="Rates"/>
/// are the app's current choice, set by the main view model.
/// </summary>
public static class Money
{
    public static string Currency { get; set; } = Currencies.Usd;
    public static ExchangeRates? Rates { get; set; }

    public static string Format(decimal amount, string from) => Format(amount, from, Currency, Rates);

    public static string Format(decimal amount, string from, string currency, ExchangeRates? rates)
    {
        var original = Amount(amount, from, converted: false);
        currency = Currencies.Normalize(currency);
        if (currency == Currencies.Usd || currency == from || rates?.Convert(amount, from, currency) is not { } converted) return original;
        return Loc.Format("money.converted", original, Amount(converted, currency, converted: true), RateDate(rates.Date));
    }

    /// <summary>
    /// A used amount and its cap (#294): "12,40 $ av 50,00 $ (≈ 131 kr av 527 kr, kurs 27 nov)"; without a rate only the original pair.
    /// </summary>
    public static string Of(decimal used, decimal limit, string from) => Of(used, limit, from, Currency, Rates);

    public static string Of(decimal used, decimal limit, string from, string currency, ExchangeRates? rates)
    {
        var original = Loc.Format("money.of", Amount(used, from, converted: false), Amount(limit, from, converted: false));
        currency = Currencies.Normalize(currency);
        if (currency == Currencies.Usd || currency == from || rates?.Convert(used, from, currency) is not { } u
            || rates.Convert(limit, from, currency) is not { } l) return original;
        return Loc.Format("money.converted", original,
            Loc.Format("money.of", Amount(u, currency, converted: true), Amount(l, currency, converted: true)), RateDate(rates.Date));
    }

    /// <summary>"12,40 $" / "$12.40": the original amount with two decimals, a converted one (≥ 100) in whole units.</summary>
    public static string Amount(decimal amount, string currency, bool converted)
    {
        var number = Number(amount, converted && Math.Abs(amount) >= 100 ? 0 : 2);
        return Loc.Format("money." + currency.ToLowerInvariant(), number);
    }

    /// <summary>A grouped number in the UI language: "1 250,40" (sv, no-break space) or "1,250.40" (en).</summary>
    public static string Number(decimal value, int decimals)
    {
        var text = Math.Round(value, decimals, MidpointRounding.AwayFromZero).ToString(decimals == 0 ? "#,0" : "#,0." + new string('0', decimals), CultureInfo.InvariantCulture);
        return Loc.Language == "sv" ? text.Replace(',', ' ').Replace('.', ',') : text;
    }

    /// <summary>"27 nov" (sv) / "27 Nov" (en): the ECB reference date of a converted amount.</summary>
    public static string RateDate(DateOnly date) => Loc.Format("money.rate.date", date.Day, Loc.Get("time.month." + date.Month));

    /// <summary>"1 $ = 10,58 kr (ECB 27 nov)": the rate in use, for the currency setting; empty with USD or without a rate.</summary>
    public static string RateText(string currency, ExchangeRates? rates)
    {
        currency = Currencies.Normalize(currency);
        if (currency == Currencies.Usd || rates?.Convert(1m, Currencies.Usd, currency) is not { } rate) return "";
        return Loc.Format("money.rate", Loc.Format("money.usd", "1"), Loc.Format("money." + currency.ToLowerInvariant(), Number(rate, 2)), RateDate(rates.Date));
    }
}
