using BoosterAI;
using Xunit;

/// <summary>The status poll slows down while the window is hidden and comes back at once when it is shown (#497).</summary>
public class PollRateTests
{
    private static (MainViewModel Vm, Func<int> Polls, Action<TimeSpan> Advance) Make(Func<bool> visible)
    {
        var now = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var polls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] }) { WindowVisible = visible, PollClock = () => now };
        vm.ResourceHistoryTick += _ => polls++; // fired by every Poll, also without tabs
        return (vm, () => polls, d => now += d);
    }

    [Fact]
    public void HiddenWindowPollsAtMostTenTimesInAMinute()
    {
        var (vm, polls, advance) = Make(() => false);
        for (var i = 0; i < 30; i++) { vm.PollTick(); advance(MainViewModel.PollInterval); }
        Assert.InRange(polls(), 1, 10);
    }

    [Fact]
    public void VisibleWindowPollsEveryTick()
    {
        var (vm, polls, advance) = Make(() => true);
        for (var i = 0; i < 30; i++) { vm.PollTick(); advance(MainViewModel.PollInterval); }
        Assert.Equal(30, polls());
    }

    [Fact]
    public void ShowingTheWindowAgainPollsAtOnceAndTheFastRateReturns()
    {
        var visible = false;
        var (vm, polls, advance) = Make(() => visible);
        vm.PollTick();
        advance(MainViewModel.PollInterval);
        vm.PollTick(); // hidden: skipped
        Assert.Equal(1, polls());
        visible = true;
        vm.PollNowIfStale();
        Assert.Equal(2, polls());
        advance(MainViewModel.PollInterval);
        vm.PollTick();
        advance(MainViewModel.PollInterval);
        vm.PollTick();
        Assert.Equal(4, polls());
    }

    /// <summary>Activating a window whose status poll has not begun must not start one.</summary>
    [Fact]
    public void ShowingTheWindowBeforePollingHasBegunPollsNothing()
    {
        var (vm, polls, _) = Make(() => true);
        vm.PollNowIfStale();
        Assert.Equal(0, polls());
    }
}
