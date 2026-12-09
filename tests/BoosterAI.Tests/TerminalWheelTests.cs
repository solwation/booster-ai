using BoosterAI;
using Xunit;

/// <summary>#437: the wheel goes to the CLI whenever it asked for mouse reports, also on the main screen.</summary>
public class TerminalWheelTests
{
    private const string E = "\u001b";

    private static TerminalEmulator Emulator(string setup)
    {
        var t = new TerminalEmulator(80, 24);
        t.Feed(setup);
        return t;
    }

    [Fact]
    public void MouseReportingOnTheMainScreenSendsSgrWheelReports()
    {
        // Claude Code's in-place renderer: mouse reporting on, no alternate screen.
        var t = Emulator(E + "[?1000h" + E + "[?1002h" + E + "[?1003h" + E + "[?1006h");
        Assert.False(t.AltScreen);
        Assert.Equal(new[] { E + "[<64;5;3M", E + "[<64;5;3M" }, TerminalWheel.Input(t, 2, 2, 4, shift: false));
        Assert.Equal(new[] { E + "[<65;1;1M" }, TerminalWheel.Input(t, -1, 0, 0, shift: false));
    }

    [Fact]
    public void WithoutSgrTheClassicEncodingIsUsed()
    {
        var t = Emulator(E + "[?1000h");
        Assert.Equal(new[] { E + "[M" + (char)96 + (char)38 + (char)36 }, TerminalWheel.Input(t, 1, 3, 5, shift: false));
    }

    [Fact]
    public void ShiftAlwaysScrollsTheScrollback()
    {
        var t = Emulator(E + "[?1003h" + E + "[?1006h" + E + "[?1049h");
        Assert.Null(TerminalWheel.Input(t, 3, 0, 0, shift: true));
    }

    [Fact]
    public void WithoutMouseReportingTheMainScreenScrollsAndTheAlternateScreenGetsArrows()
    {
        Assert.Null(TerminalWheel.Input(Emulator(""), 3, 0, 0, shift: false));
        var alt = Emulator(E + "[?1049h");
        Assert.Equal(3, TerminalWheel.Input(alt, 3, 0, 0, shift: false)!.Count);
        Assert.All(TerminalWheel.Input(alt, -1, 0, 0, shift: false)!, key => Assert.EndsWith("B", key));
    }

    [Fact]
    public void TurningMouseReportingOffGivesTheScrollbackBack()
    {
        var t = Emulator(E + "[?1000h" + E + "[?1006h" + E + "[?1000l");
        Assert.Null(TerminalWheel.Input(t, 1, 0, 0, shift: false));
    }
}
