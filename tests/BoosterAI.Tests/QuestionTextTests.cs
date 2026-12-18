using System.Text.Json;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class QuestionTextTests
{
    private static TabQuestion Parse(string text, string? format) => Assert.Single(TabChannel.Parse(
        JsonSerializer.Serialize(new { v = 1, at = 1, kind = "question", id = "q", text, format }) + "\n", null).Open);

    [Fact]
    public void FormattingIsOptInAndUnknownMarkupStaysLiteral() => UiSession.Run(() =>
    {
        const string source = "**Pick one**\n\n- `main`\n- <img src='file:///test'>\n**unfinished";
        var view = new QuestionTextBlock();
        view.Show(Parse(source, null));
        Assert.Equal(source, view.Text);
        view.Show(Parse(source, "markdown"));
        var runs = view.Inlines!.Cast<Run>().ToArray();
        Assert.Equal("Pick one\n\n• main\n• <img src='file:///test'>\n**unfinished", string.Concat(runs.Select(r => r.Text)));
        Assert.Equal(FontWeight.SemiBold, runs[0].FontWeight);
        Assert.NotEqual(view.FontFamily, runs.Single(r => r.Text == "main").FontFamily);
        view.Show(Parse(source, "html"));
        Assert.Equal(source, view.Text);
        Assert.Empty(view.Inlines!);
    });

    [Fact]
    public void TextLimitCannotSplitAnEmoji()
    {
        var prefix = new string('a', TabChannel.MaxTextLength - 1);
        Assert.Equal(prefix, Parse(prefix + "🌳", "markdown").Text);
    }
}
