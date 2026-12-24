using System.Globalization;
using System.Text.RegularExpressions;

namespace Bohm.Runtime.Host.Agent;

/// <summary>
/// Notices a sum written out in an answer that does not come out as written: «594,000 − 499,800 = 68,400». A model that
/// works a small sum in its head now and then writes a wrong result beside the right numbers, and says it again in the
/// sentence the person acts on. What is written out can be checked without a model: the turn is asked once more with
/// <see cref="Note"/>, which gives the right results.
/// Only plain sums are looked at — numbers joined by + − × ÷ and one equals sign. One written with words of scale
/// (만, 억, million), one that comes to a time or a date, or one with brackets is left alone: a sum not understood is not called wrong.
/// </summary>
internal static partial class WrongSum
{
    /// <summary>How far a written result may be from the real one, as a share of it — results are often rounded («약 3.7»).</summary>
    internal const decimal Tolerance = 0.01m;

    /// <summary>At most this many sums are named back.</summary>
    internal const int MostNamed = 5;

    /// <summary>What to ask the model once more after <paramref name="answer"/>, or <see langword="null"/> when every sum in it comes out.</summary>
    public static string? Asking(string answer)
    {
        var wrong = Find(answer);
        return wrong.Count == 0 ? null : Note(wrong);
    }

    internal static string Note(IReadOnlyList<(string Sum, decimal Result)> wrong) =>
        "Your answer above has arithmetic that is wrong: " +
        string.Join("; ", wrong.Select(w => $"«{w.Sum}» — the result is {Written(w.Result)}")) + ". " +
        "Write the same answer again with the right results, also everywhere else a wrong one was used, in the same language as before. " +
        "Answer only the person: say nothing about this message, about a mistake or about answering again.";

    /// <summary>The sums in <paramref name="answer"/> whose written result is not what they come to, with what they come to.</summary>
    internal static IReadOnlyList<(string Sum, decimal Result)> Find(string answer)
    {
        var wrong = new List<(string, decimal)>();
        foreach (Match m in Sum().Matches(answer.Replace("**", "", StringComparison.Ordinal)))
        {
            var operands = m.Groups["n"].Captures.Select(c => Number(c.Value)).ToList();
            var units = m.Groups["u"].Captures.Select(c => c.Value).ToList();
            var operators = m.Groups["op"].Captures.Select(c => c.Value[0]).ToList();
            if (Number(m.Groups["r"].Value) is not { } result || operands.Any(o => o is null)) continue;
            var resultUnit = m.Groups["ru"].Value;
            if (units.Append(resultUnit).Any(u => Scale().IsMatch(u)) || Clock().IsMatch(resultUnit)) continue;
            try
            {
                if (Evaluate([.. operands.Select(o => o!.Value)], units, operators) is not { } real) continue;
                // A share may be written as a percentage of what it is: 5,600 ÷ 49,000 = 11.4%.
                if (Near(result, real) || (resultUnit.TrimStart().StartsWith('%') && Near(result, real * 100))) continue;
                wrong.Add((Regex.Replace(m.Value.Trim(), @"\s+", " "), real));
            }
            catch (OverflowException) { }
            if (wrong.Count == MostNamed) break;
        }

        return wrong;
    }

    // × and ÷ before + and −; a percentage multiplies as its share, and added or taken away is a share of what stands before it.
    private static decimal? Evaluate(IReadOnlyList<decimal> operands, List<string> units, List<char> operators)
    {
        bool Percent(int i) => units[i].TrimStart().StartsWith('%');
        var allPercent = Enumerable.Range(0, operands.Count).All(Percent);
        decimal total = 0, term = operands[0];
        if (Percent(0) && !allPercent) term /= 100;
        var sign = 1;
        for (var i = 1; i < operands.Count; i++)
        {
            var value = operands[i];
            switch (operators[i - 1])
            {
                case '×' or 'x' or 'X' or '*':
                    term *= Percent(i) ? value / 100 : value;
                    break;
                case '÷' or '/':
                    if (value == 0) return null;
                    term /= Percent(i) ? value / 100 : value;
                    break;
                default:
                    total += sign * term;
                    sign = operators[i - 1] == '+' ? 1 : -1;
                    term = Percent(i) && !allPercent ? total * value / 100 : value;
                    break;
            }
        }

        return total + sign * term;
    }

    private static bool Near(decimal written, decimal real) =>
        Math.Abs(written - real) <= Math.Max(Math.Abs(real) * Tolerance, Places(written) switch { 0 => 1m, 1 => 0.1m, _ => 0.01m });

    private static int Places(decimal number) => (decimal.GetBits(number)[3] >> 16) & 0xFF;

    private static decimal? Number(string text) =>
        decimal.TryParse(text.Replace(",", "", StringComparison.Ordinal), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string Written(decimal number) => Math.Round(number, 2).ToString("#,0.##", CultureInfo.InvariantCulture);

    // A word of scale: the number beside it is not the number meant.
    [GeneratedRegex(@"[만억조천백万亿億千]|million|billion|thousand|hundred|^\s*[kmb]\b", RegexOptions.IgnoreCase)]
    private static partial Regex Scale();

    // A result that is a length of time or a date carries over at 60, 24 or the month's end.
    [GeneratedRegex(@"[년월일시분초]|hour|min|sec|day|month|year|^\s*[hms]\b", RegexOptions.IgnoreCase)]
    private static partial Regex Clock();

    // number unit (operator number unit)+ = number unit — not right after another number, an operator or an open bracket, and not
    // running on into more of a sum or a second number («2시간 15분»). A unit is a short word: 원, 명, 개월, %, kg. A hyphen is a
    // minus sign only with a space on both sides — a date, a range and a phone number have none.
    [GeneratedRegex(@"(?<![\d.,(×÷*/+\-−–][ \t]?|\d[^\d\s=]{1,4}[ \t]?)(?<n>\d[\d,]*(?:\.\d+)?)(?<u>[ \t]?[^\d\s=×÷*/+\-−–()]{0,4})(?:[ \t]*(?<op>[×xX*÷/+−]|(?<=[ \t])[-–](?=[ \t]))[ \t]*(?:[₩$€¥][ \t]?)?(?<n>\d[\d,]*(?:\.\d+)?)(?<u>[ \t]?[^\d\s=×÷*/+\-−–()]{0,4}))+[ \t]*=[ \t]*(?:약[ \t]*|about[ \t]+)?(?:[₩$€¥][ \t]?)?(?<r>\d[\d,]*(?:\.\d+)?)(?![\d,.]*\d)(?<ru>[ \t]?[^\d\s=×÷*/+\-−–().,]{0,4})(?![ \t]*(?:\d|[×÷*/+=−]))")]
    private static partial Regex Sum();
}
