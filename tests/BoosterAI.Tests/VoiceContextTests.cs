using System.Text;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#567: the recipient tab's trimmed context for the voice rewrite, from fake mirror and channel files.</summary>
public sealed class VoiceContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-voice-context-").FullName;
    public void Dispose() => TestFolder.Delete(_root);

    private static readonly VoiceContextTab Tab = new("Atlas › Review", "/work/atlas", "claude", "example-model");
    private const string Events = """
{"v":1,"at":200,"kind":"status","state":"working","text":"Running the OrionPipeline tests"}
{"v":1,"at":300,"kind":"question","id":"q1","text":"Which branch?","options":["main","dev"],"free":false}

""";

    private void Screen(string data, int cols = 80, int rows = 24) =>
        File.WriteAllBytes(Path.Combine(_root, TabMirror.ScreenFile("tab1")),
            [.. Encoding.ASCII.GetBytes(new MirrorHeader("s1", 0, cols, rows, false, null, 0).Format()), .. Encoding.UTF8.GetBytes(data)]);

    private TabChannelState Channel() => TabChannel.Parse(File.ReadAllText(Path.Combine(_root, TabChannel.EventsFile("tab1"))), null);

    [Fact]
    public void ContextHasLabelsStatusQuestionAndTheLastScreenLinesWithoutEscapes()
    {
        File.WriteAllText(Path.Combine(_root, TabChannel.EventsFile("tab1")), Events);
        Screen("\u001b[1mfirst line\u001b[0m\r\n\u001b[32mgreen OrionPipeline\u001b[0m\r\n╭──────╮\r\n│ > hi │\r\n╰──────╯\r\n\r\n\r\nlast");
        using var mirror = new TabMirror(_root, "tab1");
        var text = VoiceContext.Build(Tab, mirror, Channel)!;
        Assert.Equal("""
Tab: Atlas › Review
Directory: /work/atlas
Agent: claude · example-model
Status (working): Running the OrionPipeline tests
Open question: Which branch? [main | dev]
Last lines on the tab's screen:
first line
green OrionPipeline
│ > hi │

last
""".ReplaceLineEndings("\n"), text);
        Assert.DoesNotContain('\u001b', text);
    }

    [Fact]
    public void RedrawsLeaveOnlyWhatTheScreenShows()
    {
        Screen("draft one\r\u001b[2Kfinal text\r\n");
        using var mirror = new TabMirror(_root, "tab1");
        Assert.Equal(["final text"], VoiceContext.ScreenTail(mirror, 10));
    }

    [Fact]
    public void BudgetDropsTheOldestScreenLinesFirstAndKeepsOrder()
    {
        var screen = Enumerable.Range(1, 500).Select(i => $"line {i:000} " + new string('x', 40)).ToList();
        var text = VoiceContext.Compose(Tab, screen, TabChannelState.Empty, [], budget: 1000)!;
        Assert.True(text.Length <= 1000);
        Assert.StartsWith("Tab: Atlas › Review\n", text);
        Assert.EndsWith("line 500 " + new string('x', 40), text);
        Assert.DoesNotContain("line 001", text);
        var numbers = text.Split('\n').Where(l => l.StartsWith("line ")).Select(l => int.Parse(l[5..8])).ToList();
        Assert.Equal(Enumerable.Range(numbers[0], numbers.Count), numbers);
        Assert.True(VoiceContext.Compose(Tab, screen, TabChannelState.Empty, [])!.Length <= VoiceContext.Budget);
        var longLine = VoiceContext.Compose(Tab, [new string('y', 5000)], TabChannelState.Empty, [])!;
        Assert.EndsWith(new string('y', VoiceContext.LineLimit - 1) + "…", longLine);
    }

    [Fact]
    public void SecretsAreMaskedLikeTheHandoff()
    {
        const string known = "example-known-value-1234";
        var token = "ghp_" + new string('A', 24);
        var screen = new[] { "export TOKEN=" + known, "use " + token + " here", "-----BEGIN PRIVATE KEY-----", "c2VjcmV0", "-----END PRIVATE KEY-----", "after" };
        var status = new TabChannelState(new AgentStatus(AgentState.Working, "key sk-" + new string('b', 20), 1), [], []);
        var text = VoiceContext.Compose(Tab, screen, status, [known])!;
        Assert.DoesNotContain(known, text); Assert.DoesNotContain(token, text); Assert.DoesNotContain("c2VjcmV0", text); Assert.DoesNotContain("sk-bbbb", text);
        Assert.Contains("export TOKEN=[redacted]", text); Assert.Contains("use [redacted] here", text); Assert.Contains("after", text);
    }

    [Fact]
    public void NothingToTellBeyondTheLabelsIsNoContext()
    {
        Assert.Null(VoiceContext.Compose(Tab, [], TabChannelState.Empty, []));
        Assert.Null(VoiceContext.Build(Tab, null, () => throw new IOException("unreadable")));
        using var missing = new TabMirror(_root, "tab9");
        Assert.Null(VoiceContext.Build(Tab, missing, () => TabChannelState.Empty));
    }
}
