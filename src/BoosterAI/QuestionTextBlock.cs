using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>One selectable paragraph flow. Agent text can style runs, never supply markup, links or resources.</summary>
public sealed partial class QuestionTextBlock : SelectableTextBlock
{
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Show((DataContext as QuestionViewModel)?.Question);
    }

    // Only complete single-line spans, with no nesting. Unknown syntax stays visible.
    [GeneratedRegex(@"(?m)^- |\*\*[^*\r\n]+\*\*|`[^`\r\n]+`")]
    private static partial Regex Formatting();

    internal void Show(TabQuestion? question)
    {
        Inlines!.Clear();
        Text = null;
        if (question is not { Markdown: true })
        {
            Text = question?.Text;
            return;
        }

        var source = question.Text;
        var start = 0;
        foreach (Match match in Formatting().Matches(source))
        {
            if (start < match.Index) Inlines.Add(new Run(source[start..match.Index]));
            var token = match.Value;
            Inlines.Add(token[0] switch
            {
                '-' => new Run("• "),
                '*' => new Run(token[2..^2]) { FontWeight = FontWeight.SemiBold },
                _ => new Run(token[1..^1])
                {
                    FontFamily = Application.Current?.TryGetResource("MonoFont", null, out var font) == true && font is FontFamily mono
                        ? mono : new FontFamily("monospace"),
                },
            });
            start = match.Index + match.Length;
        }
        if (start < source.Length) Inlines.Add(new Run(source[start..]));
    }
}
