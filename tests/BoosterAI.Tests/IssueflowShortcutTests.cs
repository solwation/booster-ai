using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#755: Ctrl+Shift+Enter inside the Issueflow page maximizes its pane, like the terminal view's shortcut (#532).</summary>
public sealed class IssueflowShortcutTests
{
    private const uint Enter = 0x0D;

    [Fact]
    public void CtrlShiftEnterIsTheMaximizeShortcut() =>
        Assert.True(IssueflowBrowser.IsMaximizeShortcut(true, Enter, repeat: false, ctrl: true, shift: true, alt: false));

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    public void OtherModifiersReachThePage(bool ctrl, bool shift, bool alt) =>
        Assert.False(IssueflowBrowser.IsMaximizeShortcut(true, Enter, false, ctrl, shift, alt));

    [Fact]
    public void RepeatsKeyUpsAndOtherKeysReachThePage()
    {
        Assert.False(IssueflowBrowser.IsMaximizeShortcut(true, Enter, repeat: true, true, true, false));
        Assert.False(IssueflowBrowser.IsMaximizeShortcut(false, Enter, false, true, true, false));
        Assert.False(IssueflowBrowser.IsMaximizeShortcut(true, 0x41, false, true, true, false));
    }
}
