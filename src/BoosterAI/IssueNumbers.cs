using System.Collections;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>Issue numbers an agent reported (#769), without repeats. Equal when the numbers are, so a status read again is unchanged.</summary>
public sealed partial class IssueNumbers : IReadOnlyList<int>, IEquatable<IssueNumbers>
{
    public const int Max = 50;
    public static readonly IssueNumbers None = new([]);
    private readonly int[] _numbers;
    // The agent's rough estimate per number, 0-100 (#790).
    private readonly Dictionary<int, int> _progress = [];

    public IssueNumbers(IEnumerable<int> numbers) => _numbers = numbers.Where(n => n > 0).Distinct().Take(Max).ToArray();

    /// <summary>With the agent's estimates; those for other numbers or outside 0-100 are left out.</summary>
    internal IssueNumbers(IEnumerable<int> numbers, IEnumerable<KeyValuePair<int, int>> progress) : this(numbers)
    {
        foreach (var (number, percent) in progress)
            if (percent is >= 0 and <= 100 && _numbers.Contains(number)) _progress[number] = percent;
    }

    internal IReadOnlyDictionary<int, int> Progress => _progress;
    internal int? ProgressOf(int number) => _progress.TryGetValue(number, out var percent) ? percent : null;

    // "#123" as GitHub links it: not within a word, a path or an address, and not a colour in hex.
    [GeneratedRegex(@"(?<![\w/&#])#([1-9][0-9]{0,8})(?![\w-])", RegexOptions.CultureInvariant)]
    private static partial Regex Mention();

    /// <summary>These numbers, then those written as <c>#123</c> in <paramref name="text"/>.</summary>
    public IssueNumbers With(string text)
    {
        var mentioned = Mention().Matches(text).Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        return mentioned.Count == 0 ? this : new(_numbers.Concat(mentioned), _progress);
    }

    public int this[int index] => _numbers[index];
    public int Count => _numbers.Length;
    public IEnumerator<int> GetEnumerator() => ((IEnumerable<int>)_numbers).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _numbers.GetEnumerator();
    public bool Equals(IssueNumbers? other) => other is not null && _numbers.AsSpan().SequenceEqual(other._numbers)
        && _progress.Count == other._progress.Count && _progress.All(p => other.ProgressOf(p.Key) == p.Value);
    public override bool Equals(object? obj) => Equals(obj as IssueNumbers);
    public override int GetHashCode() => _numbers.Aggregate(17, HashCode.Combine);
}
