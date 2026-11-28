using Avalonia.Threading;
using BoosterAI;
using Xunit;

/// <summary>
/// #297: Codex's monthly credit limit (<c>rateLimits.individualLimit</c> from <c>codex app-server</c>'s <c>account/rateLimits/read</c>):
/// parsed from the same read as the resets, shown in credits (never money) on the Accounts page and in the status popup, and nothing
/// changes when the field is missing.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class MonthlyCreditsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-monthly").FullName;
    private readonly string _language = Loc.Language;
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NextMonth = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public MonthlyCreditsTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    private static string Read(string result) => "banner\n" + CodexResets.Marker + "{\"result\":" + result + "}\n";

    private static string WithLimit(string individualLimit) =>
        Read("{\"rateLimits\":{\"credits\":{\"hasCredits\":true,\"unlimited\":false,\"balance\":null},\"individualLimit\":" + individualLimit
            + ",\"spendControlReached\":false,\"planType\":\"team\"},\"rateLimitResetCredits\":{\"availableCount\":1}}");

    [Fact]
    public void ReadsTheMonthlyLimitBesideTheResets()
    {
        var read = CodexResets.ParseApp(WithLimit("""{"limit":"5000","used":"1200","remainingPercent":76,"resetsAt":1796083200}"""));
        Assert.Equal(new ResetCredits(1, false), read.Resets);
        Assert.Equal(new MonthlyCredits(5000m, 1200m, 24, DateTimeOffset.FromUnixTimeSeconds(1796083200)), read.Monthly);

        // Decimal strings and plain numbers count too; without remainingPercent the share is used of limit.
        var m = CodexResets.ParseMonthly(WithLimit("""{"limit":2000,"used":"500.5","resetsAt":null}"""))!;
        Assert.Equal(2000m, m.Limit);
        Assert.Equal(500.5m, m.Used);
        Assert.Equal(25.025, m.UsedPercent, 6);
        Assert.Null(m.ResetsAt);
    }

    [Fact]
    public void AMissingNullOrBrokenFieldIsNoLimit()
    {
        // Missing or null: the plans that have none (the user's today); the resets are read as before.
        var plain = CodexResets.ParseApp(Read("""{"rateLimits":{"primary":{"usedPercent":48}},"rateLimitResetCredits":{"availableCount":2}}"""));
        Assert.Equal(new CodexAppRead(new ResetCredits(2, false), null), plain);
        Assert.Null(CodexResets.ParseMonthly(WithLimit("null")));
        Assert.Null(CodexResets.ParseMonthly(Read("""{"rateLimits":null}""")));
        Assert.Null(CodexResets.ParseMonthly(Read("""{"individualLimit":{"limit":"5000","used":"1"}}"""))); // only under rateLimits
        // Garbage values: never a guessed limit.
        foreach (var broken in new[]
        {
            "\"5000\"", "[]", "{}", """{"limit":"5000"}""", """{"used":"1200"}""", """{"limit":"abc","used":"1200"}""",
            """{"limit":"5000","used":"lots"}""", """{"limit":"0","used":"0"}""", """{"limit":"-5000","used":"1200"}""",
            """{"limit":"5000","used":"-1"}""", """{"limit":true,"used":"1"}""", """{"limit":"5000","used":null}""",
            """{"limit":"1e99","used":"1"}""", """{"limit":" ","used":"1"}""",
        })
            Assert.Null(CodexResets.ParseMonthly(WithLimit(broken)));
        Assert.Null(CodexResets.ParseMonthly(null));
        Assert.Null(CodexResets.ParseMonthly(CodexResets.Marker + """{"error":"not logged in"}"""));
        Assert.Equal(CodexAppRead.None, CodexResets.ParseApp(CodexResets.Marker + "{broken"));
        // A broken share or reset time falls back to used of limit and no reset time.
        var odd = CodexResets.ParseMonthly(WithLimit("""{"limit":"4000","used":"1000","remainingPercent":"76","resetsAt":"soon"}"""))!;
        Assert.Equal(25, odd.UsedPercent);
        Assert.Null(odd.ResetsAt);
        Assert.Equal(25, CodexResets.ParseMonthly(WithLimit("""{"limit":"4000","used":"1000","remainingPercent":250,"resetsAt":-5}"""))!.UsedPercent);
    }

    [Fact]
    public void FormatsCreditsInTheUiLanguageNeverMoney()
    {
        var monthly = new MonthlyCredits(5000m, 1200m, 24, NextMonth);
        var resets = LimitText.Resets(NextMonth, Now);
        Assert.Equal("1\u00a0200 av 5\u00a0000 använda · återställs " + resets, LimitText.MonthlyCredits(monthly, Now));
        Assert.Equal("Krediter per månad: 1\u00a0200 av 5\u00a0000 använda · återställs " + resets, LimitText.MonthlyCreditsLine(monthly, Now));
        Assert.Equal("0 av 12\u00a0500,5 använda", LimitText.MonthlyCredits(new MonthlyCredits(12500.5m, 0m, 0, null), Now));
        Assert.DoesNotContain("$", LimitText.MonthlyCreditsLine(monthly, Now));
        Assert.DoesNotContain("kr", LimitText.MonthlyCreditsLine(monthly, Now).Replace("Krediter", ""));

        Loc.Use("en");
        resets = LimitText.Resets(NextMonth, Now);
        Assert.Equal("Monthly credits: 1,200 of 5,000 used · resets " + resets, LimitText.MonthlyCreditsLine(monthly, Now));
        Assert.Equal("0 of 12,500.5 used", LimitText.MonthlyCredits(new MonthlyCredits(12500.5m, 0m, 0, null), Now));
    }

    private static MainViewModel Setup(CodexAppRead read)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Gamma", Directory = "/srv/gamma", Llm = "codex" }] })
        {
            LimitsClock = () => Now,
            AccountLimitsEnabled = true,
            CodexResetsEnabled = true,
            QuotaNotify = (_, _) => { },
        };
        vm.ShowNotification = (_, _, _) => { };
        vm.ReadAccountLimits = (_, cli, _) => Task.FromResult(cli == "codex"
            ? new AccountLimits(null, new LimitWindow(40, Now.AddDays(3), 10080), null, Now.AddMinutes(-2)) { SessionAbsent = true }
            : AccountLimits.Unknown);
        vm.ReadCodexResets = (_, _) => Task.FromResult(read);
        foreach (var t in vm.Tabs) t.SetState(TabState.Running, null, activity: Activity.Busy);
        return vm;
    }

    [Fact]
    public async Task AccountsAndPopupShowTheirOwnMeter()
    {
        var vm = Setup(new CodexAppRead(new ResetCredits(1, false), new MonthlyCredits(5000m, 1200m, 24, NextMonth)));
        await vm.AccountsEditor("codex")!.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();

        var row = vm.AccountsEditor("codex")!.Rows[0];
        Assert.True(row.HasMonthly);
        Assert.Equal("Krediter per månad", row.MonthlyLabel);
        Assert.Equal(24, row.MonthlyPercent);
        Assert.Equal("1\u00a0200 av 5\u00a0000 använda · återställs " + LimitText.Resets(NextMonth, Now), row.MonthlyText);
        Assert.Equal("1 reset kvar", row.ResetsText);

        var gamma = vm.Tabs[0];
        Assert.True(gamma.HasPeekBlock);
        Assert.Equal("Krediter per månad: 1\u00a0200 av 5\u00a0000 använda · återställs " + LimitText.Resets(NextMonth, Now), gamma.PeekMonthlyText);
        var meter = Assert.Single(gamma.PeekLimitRows, r => r.Label == "Månad");
        Assert.Equal("76 % kvar", meter.RemainingText);
        Assert.Equal("24 % använt", meter.UsedText);
        Assert.Equal("", meter.ResetText); // the reset is on the line below
        Assert.Contains("1\u00a0200 av 5\u00a0000 använda", meter.Name);
        // The monthly limit is shown, not counted: the compact status still follows the plan windows.
        Assert.Equal("60 %", gamma.StatusIndicatorText);

        // Past its reset time the old month says nothing until the next read.
        vm.LimitsClock = () => NextMonth.AddMinutes(1);
        Assert.False(row.HasMonthly);
        Assert.False(gamma.HasPeekMonthly);
    }

    [Fact]
    public async Task WithoutTheFieldEverythingIsAsBefore()
    {
        var vm = Setup(new CodexAppRead(new ResetCredits(1, false)));
        await vm.AccountsEditor("codex")!.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        var row = vm.AccountsEditor("codex")!.Rows[0];
        Assert.False(row.HasMonthly);
        Assert.Equal("", row.MonthlyText);
        var gamma = vm.Tabs[0];
        Assert.False(gamma.HasPeekMonthly);
        Assert.Equal("", gamma.PeekMonthlyText);
        Assert.Equal(["Vecka"], gamma.PeekLimitRows.Select(r => r.Label));
        Assert.Equal("1 reset kvar", gamma.PeekResetsText);
    }

    [Fact]
    public async Task AMonthlyLimitWithoutAResetCountStillShows()
    {
        var vm = Setup(new CodexAppRead(null, new MonthlyCredits(5000m, 4600m, 92, null)));
        await vm.AccountsEditor("codex")!.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        var row = vm.AccountsEditor("codex")!.Rows[0];
        Assert.False(row.HasResets);
        Assert.Equal("4\u00a0600 av 5\u00a0000 använda", row.MonthlyText);
        Assert.Equal("Krediter per månad: 4\u00a0600 av 5\u00a0000 använda", vm.Tabs[0].PeekMonthlyText);
        Assert.True(Assert.Single(vm.Tabs[0].PeekLimitRows, r => r.Label == "Månad").Warn);
    }
}
