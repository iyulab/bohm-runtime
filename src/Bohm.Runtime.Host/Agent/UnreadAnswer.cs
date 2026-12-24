using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Host.Agent;

/// <summary>
/// Notices an answer full of numbers that came from nowhere. A page read for an earlier question is left out of the
/// conversation (its title and address stay, with a word to read it again); asked a second question about it, a model now and
/// then does not read it again and writes a table of invented figures instead. When nothing was read for this question,
/// an earlier reading is left out, and most of the answer's figures are found nowhere in the conversation, the turn is
/// asked once more with <see cref="Note"/> — which leaves room for figures it worked out itself.
/// </summary>
internal static partial class UnreadAnswer
{
    /// <summary>Fewer unknown figures than this are left alone — one or two may be worked out from what was said.</summary>
    internal const int FewestFigures = 3;

    /// <summary>The words the host writes in place of a reading it left out (see the caller's notice).</summary>
    internal const string LeftOut = "left out here";

    internal const string Note =
        "Your answer above gives figures that are nowhere in this conversation, and you read no page for this question: the text of a page read earlier is no longer here. " +
        "Do not answer from memory. Read the page again now (read_data or read_page for that tab) and answer from what it says; if it does not say, tell the person so. " +
        "Only if you worked the figures out from numbers in this conversation, write the same answer again. " +
        "Either way, say nothing to the person about this message or about answering again.";

    /// <summary>What to ask the model once more after <paramref name="answer"/>, or <see langword="null"/>.</summary>
    public static string? Asking(string answer, IReadOnlyList<ChatMessage> conversation)
    {
        var asked = conversation.Count - 1;
        while (asked >= 0 && conversation[asked].Role != ChatRole.User) asked--;
        // Something was read or done for this question: its figures are not looked at.
        if (asked < 0 || conversation.Skip(asked + 1).Any(m => m.Contents.OfType<FunctionResultContent>().Any())) return null;
        var said = conversation.SelectMany(m => m.Contents).Select(c => c switch
        {
            TextContent t => t.Text,
            FunctionResultContent r => r.Result as string ?? r.Result?.ToString(),
            _ => null,
        }).Where(t => !string.IsNullOrEmpty(t)).ToList();
        if (!conversation.Take(asked).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Any(r => (r.Result as string ?? r.Result?.ToString() ?? "").Contains(LeftOut, StringComparison.Ordinal))) return null;

        var known = said.SelectMany(t => Figures(t!)).ToHashSet(StringComparer.Ordinal);
        var figures = Figures(answer).Distinct(StringComparer.Ordinal).ToList();
        var unknown = figures.Count(f => !known.Contains(f));
        return unknown >= FewestFigures && unknown * 2 > figures.Count ? Note : null;
    }

    // Numbers of three digits or more, without their separators; a year is not a figure.
    private static IEnumerable<string> Figures(string text) =>
        Figure().Matches(text).Select(m => m.Value.Replace(",", "", StringComparison.Ordinal))
            .Where(n => n.Length >= 3 && !(n.Length == 4 && (n.StartsWith("19", StringComparison.Ordinal) || n.StartsWith("20", StringComparison.Ordinal))));

    [GeneratedRegex(@"\d[\d,]*\d")]
    private static partial Regex Figure();
}
