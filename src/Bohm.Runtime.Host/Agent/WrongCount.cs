using System.Globalization;
using System.Text.RegularExpressions;

namespace Bohm.Runtime.Host.Agent;

/// <summary>
/// Notices an answer that says how many there are and then lists another number of them: «모두 6건입니다:» over five lines.
/// The count and the list are both written out, so they can be held against each other without a model; the turn is asked
/// once more with <see cref="Note"/>, which does not say which of the two is right.
/// Only a line that hands over to the list right under it is looked at, and only when that list is the only one. A list said to
/// be a part («대표적인», «외 3건»), and one whose lines carry counts of their own, are left alone.
/// </summary>
internal static partial class WrongCount
{
    /// <summary>What to ask the model once more after <paramref name="answer"/>, or <see langword="null"/>.</summary>
    public static string? Asking(string answer) => Find(answer) is { } found ? Note(found.Said, found.Listed) : null;

    internal static string Note(string said, int listed) =>
        $"Your answer above says «{said}», but the list under it has {listed}. " +
        "Go through the results again, count what belongs in the list, and write the same answer again with the number and the list agreeing, in the same language as before. " +
        "If the list was meant to be a part of them, or is not a list of them, say so in it or write the same answer again. " +
        "Answer only the person: say nothing about this message, about a mistake or about answering again.";

    /// <summary>The count said and the number listed under it, when they differ.</summary>
    internal static (string Said, int Listed)? Find(string answer)
    {
        var lines = answer.Replace("**", "", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd()).ToList();
        var first = lines.FindIndex(l => Item().IsMatch(l) || Row().IsMatch(l));
        if (first < 1) return null;
        var over = lines.FindLastIndex(first - 1, l => l.Length > 0);
        if (over < 0 || !HandsOver().IsMatch(lines[over]) || Part().IsMatch(lines[over])) return null;
        // The last count of the line that is not what the others are taken from («24건 중 6건»).
        var claim = Count().Matches(lines[over]).LastOrDefault();
        if (claim is null) return null;
        var said = int.Parse(claim.Groups["n"].Value, CultureInfo.InvariantCulture);
        var unit = claim.Groups["u"].Value;

        List<string> listed;
        int end;
        if (Row().IsMatch(lines[first]))
        {
            end = first;
            while (end < lines.Count && Row().IsMatch(lines[end])) end++;
            var rows = lines[first..end];
            // A table has its heading and the rule under it; without them this is not one.
            if (rows.Count < 3 || !Rule().IsMatch(rows[1])) return null;
            listed = rows[2..];
        }
        else
        {
            // The lines at the first one's indent; what is indented further belongs to the line above it, and empty lines may stand between.
            var indent = Indent(lines[first]);
            listed = [];
            for (end = first; end < lines.Count; end++)
            {
                if (lines[end].Length == 0 || Indent(lines[end]) > indent) continue;
                if (!Item().IsMatch(lines[end])) break;
                listed.Add(lines[end]);
            }
        }

        if (listed.Count < 2 || listed.Count == said) return null;
        var after = lines[end..];
        if (after.Any(l => Item().IsMatch(l) || Row().IsMatch(l)) || after.Concat(listed).Any(l => Rest().IsMatch(l))) return null;
        if (listed.Any(l => Total().IsMatch(l) || Regex.IsMatch(l, $@"\d\s*{Regex.Escape(unit)}(?![\p{{L}}])"))) return null;
        return (claim.Value.Trim(), listed.Count);
    }

    private static int Indent(string line) => line.Length - line.AsSpan().TrimStart().Length;

    [GeneratedRegex(@"^\s*(?:[-*•]|\d{1,3}[.)])\s+\S")]
    private static partial Regex Item();

    [GeneratedRegex(@"^\s*\|.*\|$")]
    private static partial Regex Row();

    [GeneratedRegex(@"^\s*\|[\s:|-]+\|$")]
    private static partial Regex Rule();

    // «총 6건», «모두 6 개», «there are 6 notices» — said as the whole number, and not the number others are taken from.
    [GeneratedRegex(@"(?:(?:총|모두|전부)\s*(?<n>\d{1,3})\s*(?<u>건|개|명|곳|편|권|종|가지|점|팀|대)(?!\s*(?:중|가운데|에서|[월년]))|\b(?:a total of|total of|there are|there were|found)\s+(?<n>\d{1,3})\s+(?<u>[a-z]+))", RegexOptions.IgnoreCase)]
    private static partial Regex Count();

    [GeneratedRegex(@"[:：]$|다음과\s*같|아래와\s*같|\bas follows\b|\bthe following\b", RegexOptions.IgnoreCase)]
    private static partial Regex HandsOver();

    [GeneratedRegex(@"대표|일부|주요|상위|예를\s*들|예시|눈에\s*띄|먼저|\b(?:some|main|top|first|such as|including|for example|e\.g\.)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Part();

    // Words that say the list does not go through all of them.
    [GeneratedRegex(@"외\s*\d|\s외\b|나머지|생략|이하|\.\.\.|…|\b(?:more|others|remaining|rest|omitted)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rest();

    [GeneratedRegex(@"합계|총계|소계|\btotal\b", RegexOptions.IgnoreCase)]
    private static partial Regex Total();
}
