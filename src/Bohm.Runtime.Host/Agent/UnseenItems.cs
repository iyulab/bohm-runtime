using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Host.Agent;

/// <summary>
/// Notices a list carried on past what was read: the first page of a list gives «Report 23» to «Report 14», the next page
/// could not be opened, and the answer goes on with «Report 13», «Report 12» as if it had been. The names follow a pattern,
/// so the ones made up look like the ones read. A name with a number in it is held against the conversation; when a
/// list has names of one shape (the same but for the numbers) of which some were read and others are nowhere, the turn is
/// asked once more with <see cref="Note"/>.
/// Only names that begin with a word are looked at — a line that begins with a number is a date, an amount or a rank, which
/// an answer may well have worked out. The same look comes of a request for new names («propose the next three»), which no
/// text here tells apart, so the note puts that case first: worded the other way round it made models take back good answers.
/// A shape none of whose names were read is the model's own, and is left alone.
/// </summary>
internal static partial class UnseenItems
{
    /// <summary>Fewer names of one shape than this, read or not, are no pattern.</summary>
    internal const int Fewest = 2;

    private const int MostNamed = 5;
    private const int LongestName = 60;

    /// <summary>What to ask the model once more after <paramref name="answer"/>, or <see langword="null"/>.</summary>
    public static string? Asking(string answer, IReadOnlyList<ChatMessage> conversation) =>
        Find(answer, conversation) is { Count: > 0 } unseen ? Note(unseen) : null;

    internal static string Note(IReadOnlyList<string> unseen) =>
        $"Your answer above lists items that are nowhere in what you read: {string.Join(", ", unseen.Take(MostNamed).Select(i => $"«{i}»"))}{(unseen.Count > MostNamed ? $" and {unseen.Count - MostNamed} more" : "")}. " +
        "Which are they? If the person asked you for new ones (a proposal, a plan, an example), they are right: write the same answer again, whole, with these items in it. " +
        "If you gave them as things that are there, they are filled in from a pattern: read the page they are on now if it can be read; otherwise write the answer again without them, and say which part you could not read. " +
        "Write in the same language as before, and say nothing to the person about this message or about answering again.";

    /// <summary>The names listed that are nowhere in the conversation, while others of their shape are.</summary>
    internal static IReadOnlyList<string> Find(string answer, IReadOnlyList<ChatMessage> conversation)
    {
        // What a picture shows is not in the text: names read off one would look made up.
        if (conversation.Any(m => m.Contents.OfType<DataContent>().Any())) return [];
        var names = Names(answer).DistinctBy(n => n.Plain, StringComparer.Ordinal).ToList();
        if (names.Count < Fewest * 2) return [];
        // Read is what a tool gave back; the person's words and the model's own earlier ones are no page, but naming them again makes nothing up.
        var contents = conversation.Where(m => m.Role != ChatRole.System).SelectMany(m => m.Contents).ToList();
        var pages = Plain(string.Join('\n', contents.OfType<FunctionResultContent>().Select(Text)));
        var said = Plain(string.Join('\n', contents.Select(Text).Where(t => t.Length > 0)));
        return [.. names.GroupBy(n => Number().Replace(n.Plain, "#"), StringComparer.Ordinal).SelectMany(shape =>
        {
            var (read, unseen) = (shape.Where(n => Contains(pages, n.Plain)).ToList(), shape.Where(n => !Contains(said, n.Plain)).ToList());
            return read.Count >= Fewest && unseen.Count >= Fewest ? unseen.Select(n => n.Shown) : [];
        })];
    }

    /// <summary>The name each line of a list, a table or a run of lines begins with, when it has a word first and a number after.</summary>
    private static IEnumerable<(string Shown, string Plain)> Names(string answer)
    {
        foreach (var line in answer.Replace("**", "", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()))
        {
            // A row's name is its first cell with a letter in it («13 | Report 13 | Form»), in a table drawn with bars or with tabs.
            var cell = line.StartsWith('|') || line.Contains('\t', StringComparison.Ordinal)
                ? line.Split('|', '\t').FirstOrDefault(c => c.Any(char.IsLetter))
                : Marker().Replace(line, "");
            if (cell is null) continue;
            var name = Trailing().Split(cell.Trim(), 2)[0].Trim();
            var plain = Plain(name);
            if (plain.Length <= LongestName && WordThenNumber().IsMatch(plain)) yield return (name, plain);
        }
    }

    private static string Text(AIContent content) => content switch
    {
        TextContent t => t.Text,
        FunctionResultContent r => r.Result as string ?? r.Result?.ToString() ?? "",
        FunctionCallContent { Arguments: { } arguments } => string.Join('\n', arguments.Values.Select(v => v?.ToString())),
        _ => "",
    };

    /// <summary>Letters and digits only, in lower case, so that a page's spacing and an answer's punctuation do not matter;
    /// a gap between two digits stays one, or «Report 1» beside «23» would read as «Report 123».</summary>
    private static string Plain(string text)
    {
        var plain = new StringBuilder(text.Length);
        var gap = false;
        foreach (var c in text)
        {
            if (!char.IsLetterOrDigit(c)) { gap = true; continue; }
            if (gap && plain.Length > 0 && char.IsDigit(plain[^1]) && char.IsDigit(c)) plain.Append(' ');
            gap = false;
            plain.Append(char.ToLowerInvariant(c));
        }
        return plain.ToString();
    }

    // «Report 1» is not in «Report 13»: a name that ends with a number has to end there.
    private static bool Contains(string said, string name)
    {
        for (var at = said.IndexOf(name, StringComparison.Ordinal); at >= 0; at = said.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            var end = at + name.Length;
            if (!char.IsDigit(name[^1]) || end == said.Length || !char.IsDigit(said[end])) return true;
        }
        return false;
    }

    [GeneratedRegex(@"^(?:[-*•]|\d{1,3}[.)])\s+")]
    private static partial Regex Marker();

    // What follows a name in its line: «Report 13 — Form», «Report 13: a form», «Report 13 (form)».
    [GeneratedRegex(@"\s+[—–-]\s+|[:：(（]")]
    private static partial Regex Trailing();

    [GeneratedRegex(@"^\p{L}{2,}.*\d")]
    private static partial Regex WordThenNumber();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();
}
