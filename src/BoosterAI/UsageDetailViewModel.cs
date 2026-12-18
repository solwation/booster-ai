using System.ComponentModel;

namespace BoosterAI;

/// <summary>One range the usage detail view (#350) offers: null fits the range to the history, as the status popup does.</summary>
public sealed record UsageSpanChoice(TimeSpan? Span, string Label, string Name);

/// <summary>
/// The full-window detail view of one tab: separate resource and token modes, with the selected agent, account and model,
/// the applicable reported plan windows, and the account's usage history from
/// the same persistent <see cref="UsageHistory"/> as the status popup (#349), over a chosen or fitted range, with tab start lines
/// and the burn rate against the account's normal, and what was used today (#562, <see cref="TodayUsage"/>). It follows the tab: a new reading or another agent, account or model updates it.
/// The popup's actions (↻ after an error, "Använd reset" #293) come from the tab itself (<see cref="Tab"/>).
/// </summary>
public sealed partial class UsageDetailViewModel : Observable, IDisposable
{
    private readonly MainViewModel _owner;
    private UsageSpanChoice _span;
    private readonly bool _sample;

    public UsageDetailViewModel(MainViewModel owner, TabViewModel tab, bool showResourceHistory = false, bool sample = false)
    {
        _owner = owner;
        _sample = sample;
        Tab = tab;
        Spans =
        [
            new(null, Loc.Get("usage.detail.span.auto"), Loc.Get("usage.detail.span.auto.name")),
            .. ChartSpans.UsageHours.Where(h => h > 0).Select(h =>
            {
                var span = TimeSpan.FromHours(h);
                var label = h < 24 ? Loc.Format("usage.detail.span.hours", h) : Loc.FormatCount("usage.detail.span.days", h / 24);
                return new UsageSpanChoice(span, label, UsageChartModel.SpanText(span));
            }),
        ];
        // #658: the period and the resource range last chosen in any tab.
        var hours = owner.UsageChartHours;
        _span = Spans.First(span => (span.Span?.TotalHours ?? 0) == hours);
        var minutes = owner.ResourceHistoryMinutes;
        _resourceSpan = ResourceSpans.First(span => span.Span!.Value.TotalMinutes == minutes);
        Tab.PropertyChanged += OnTabChanged;
        ShowResourceHistory = showResourceHistory;
        if (!ShowResourceHistory)
        {
            CreateTokens();
            RefreshToday();
        }
        if (ShowResourceHistory)
        {
            RefreshResourceHistory(DateTime.UtcNow);
            _owner.ResourceHistoryTick += RefreshResourceHistory;
        }
    }

    public TabViewModel Tab { get; }

    public IReadOnlyList<UsageSpanChoice> Spans { get; }

    public UsageSpanChoice SelectedSpan
    {
        get => _span;
        set
        {
            if (value is null || !Set(ref _span, value)) return;
            RaiseChart();
            if (!_sample) _owner.RememberUsageChartHours((int)(value.Span?.TotalHours ?? 0));
        }
    }

    /// <summary>"Atlas" as the view's title.</summary>
    public string Title => Tab.Name.Trim();

    public string AgentText => Loc.Display("llm", Tab.Llm);

    /// <summary>The account's name; "Standard" for the default account without a name of its own.</summary>
    public string AccountText => Tab.AccountLabel is { Length: > 0 } label ? label : Loc.Get("account.default");

    public string ModelText => Tab.ModelLabel;

    /// <summary>The account key the history and limits are kept under; "\0" never matches (an account that no longer exists).</summary>
    private string Key => Tab.QuotaAccountKey ?? "\0";

    /// <summary>Include the reported Fable window only for a tab that selects a Fable model.</summary>
    private bool IncludeFable => Tab.UsesFableQuota;

    private LimitIndicator? Limit => _owner.LimitIndicatorOf(Tab.Llm, Key, includeFable: IncludeFable);

    /// <summary>Every current window with its remaining share and reset time, plus Codex's monthly credit limit (#297).</summary>
    public IReadOnlyList<LimitRow> LimitRows => [.. Limit?.Visible ?? [], .. Tab.PeekMonthlyRow is { } m ? new[] { m } : []];
    public bool HasLimitRows => LimitRows.Count > 0;
    public string LimitAge => Limit?.Age ?? "";
    public bool HasLimitAge => LimitAge.Length > 0;

    /// <summary>An agent that reports no plan limits (aider, a shell tab ...): the view says so instead of empty sections.</summary>
    public bool ShowUsageChart => !ShowResourceHistory && ReportsLimits;
    public bool ReportsLimits => AccountLimitsProbe.Supports(Tab.Llm);
    public bool HasNoLimitsNote => !ReportsLimits;
    /// <summary>A limit-capable agent whose levels are not known yet.</summary>
    public bool HasLimitsUnknown => ReportsLimits && !HasLimitRows && !Tab.HasPeekResets;

    public UsageChartData? Chart => _owner.UsageChartOf(Tab.Llm, Key, IncludeFable, _span.Span);
    public bool HasChart => Chart is not null;
    public string SpanText => Chart?.SpanText ?? "";
    public string BurnText => Chart?.BurnText ?? "";
    public bool HasBurn => BurnText.Length > 0;
    public bool Unusual => Chart?.Burn?.Unusual == true;
    /// <summary>Limits are reported but too few readings are saved for a chart yet (#349).</summary>
    public bool HasChartPending => ReportsLimits && !HasChart;

    /// <summary>The status popup's ↻ after the CLI exited with an error (#153), here too.</summary>
    public bool CanRestart => ShowResourceHistory && Tab is { IsExitError: true, ShowReload: true };

    /// <summary>The status popup's "Använd reset" on credits with a free reset left (#293), here too.</summary>
    public bool CanUseReset => Tab.CanPeekUseReset;

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.IsExitError) or nameof(TabViewModel.ShowReload)) Raise(nameof(CanRestart));
        if (e.PropertyName is nameof(TabViewModel.CanPeekUseReset)) Raise(nameof(CanUseReset));
        switch (e.PropertyName)
        {
            case nameof(TabViewModel.IsBoosted) when ShowResourceHistory: RefreshResourceHistory(DateTime.UtcNow); break;
            case nameof(TabViewModel.Name): Raise(nameof(Title)); break;
            case nameof(TabViewModel.Llm) or nameof(TabViewModel.AccountLabel) or nameof(TabViewModel.Model):
                foreach (var n in new[] { nameof(AgentText), nameof(AccountText), nameof(ModelText), nameof(ReportsLimits), nameof(HasNoLimitsNote) }) Raise(n);
                if (!ShowResourceHistory) CreateTokens();
                Raise(nameof(ShowUsageChart));
                RaiseLimits();
                RaiseChart();
                RefreshToday();
                break;
            // The tab raises these on every new reading of the account's limits and history.
            case nameof(TabViewModel.PeekLimitRows) or nameof(TabViewModel.HasPeekResets): RaiseLimits(); break;
            case nameof(TabViewModel.PeekUsage): RaiseChart(); RefreshToday(); break;
        }
    }

    private void RaiseLimits()
    {
        foreach (var n in new[] { nameof(LimitRows), nameof(QuotaRows), nameof(HasLimitRows), nameof(LimitAge), nameof(HasLimitAge), nameof(HasLimitsUnknown) }) Raise(n);
    }

    private void RaiseChart()
    {
        foreach (var n in new[] { nameof(Chart), nameof(HasChart), nameof(SpanText), nameof(BurnText), nameof(HasBurn), nameof(Unusual), nameof(HasChartPending) }) Raise(n);
    }

    public void Dispose()
    {
        Tab.PropertyChanged -= OnTabChanged;
        Tab.PropertyChanged -= OnResourcesChanged;
        _owner.ResourceHistoryTick -= RefreshResourceHistory;
        StopToday();
    }
}
