using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// #789: an issue number read aloud is a name, not an amount: "#4119" is said "four one one nine". Digits become words, since voices may
/// join spaced digits into one number again. Only what is spoken changes; amounts, percentages, versions and times stay as they are.
/// </summary>
internal static partial class SpokenIssueNumbers
{
    private static readonly string[] English = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];
    private static readonly string[] Swedish = ["noll", "ett", "två", "tre", "fyra", "fem", "sex", "sju", "åtta", "nio"];

    // Not a colour or an anchor (#12ab), nor C#12.
    [GeneratedRegex(@"(?<!&|\b[CF])#(?<n>[0-9]{1,7})(?!\w)", RegexOptions.CultureInvariant)]
    private static partial Regex Hash { get; }

    // "issue 4119", "ärende nr 4119" and "issues 4119, 4120 and 4121"; not "issue 4.1" or "issues 40 %".
    [GeneratedRegex(@"\b(?:issues?|ärende(?:t|n|na)?)\s+(?:(?:number|no\.?|nummer|nr\.?)\s+)?(?<n>[0-9]{1,7})(?!\w|[.,:][0-9]|\s?%)"
        + @"(?:(?:\s*,\s*(?:(?:and|or|och|eller)\s+)?|\s+(?:and|or|to|och|eller|till)\s+|\s*[-–]\s*)(?<n>[0-9]{1,7})(?!\w|[.,:][0-9]|\s?%))*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Named { get; }

    internal static string Say(string text, string language)
    {
        var words = language == "sv" ? Swedish : English;
        string Digits(string number) => string.Join(' ', number.Select(d => words[d - '0']));
        text = Hash.Replace(text, m => (m.Index > 0 && char.IsLetterOrDigit(text[m.Index - 1]) ? " " : "") + Digits(m.Groups["n"].Value));
        return Named.Replace(text, m =>
        {
            var said = m.Value;
            var first = m.Groups["n"].Captures[0].Length;
            // From the end, so the earlier positions hold. A much shorter or longer number after "and" is an amount ("issue 4119 and 12 tabs").
            foreach (var n in m.Groups["n"].Captures.Reverse().Where(c => Math.Abs(c.Length - first) <= 1))
                said = said[..(n.Index - m.Index)] + Digits(n.Value) + said[(n.Index - m.Index + n.Length)..];
            return said;
        });
    }
}
