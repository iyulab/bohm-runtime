using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Host.Agent;

/// <summary>
/// Notices an answer written in another language than the question, wholly or in pieces. Asked in Korean about a page in
/// English, a model now and then answers wholly in English, though it is told to answer in the language of the question:
/// the question's letters are mostly of one script other than Latin (Hangul, kana, Han, Cyrillic …) and the answer's are
/// nearly all Latin. Asked in Korean, a model also now and then writes a Korean answer with a Chinese word in it («扩大到»)
/// that neither the person nor any page wrote. Either way the turn is asked once more, with <see cref="Note"/> or
/// <see cref="FragmentNote"/>, each of which leaves room for a person who asked for another language.
/// </summary>
internal static class OtherLanguageAnswer
{
    /// <summary>An answer with fewer letters than this is not looked at — a name, a code or a short label is often Latin.</summary>
    internal const int FewestLetters = 40;

    /// <summary>The share of an answer's letters that are Latin at which it is written in a Latin-script language.</summary>
    internal const double LatinShare = 0.9;

    /// <summary>
    /// The fewest Han characters in a row that count as a word of another language in a Hangul answer — one alone is
    /// often a unit or a symbol (年, 円).
    /// </summary>
    internal const int ShortestHanWord = 2;

    internal const string Note =
        "Your answer above is not in the language the person wrote in. " +
        "Unless they asked for it in another language (a translation, say), write the same answer again in the language they wrote in, " +
        "keeping a name as you wrote it when you are not sure of its usual spelling in that language. " +
        "If they did ask for another language, write it again as before. " +
        "Either way, answer only the person: say nothing about this message or about answering again.";

    internal static string FragmentNote(IEnumerable<string> words) =>
        $"Your answer above has words of another language mixed into it ({string.Join(", ", words.Select(w => $"«{w}»"))}) that neither the person nor the pages wrote. " +
        "Unless the person asked for those words, write the same answer again wholly in the language they wrote in. " +
        "If they did ask for them, write it again as before. " +
        "Either way, answer only the person: say nothing about this message or about answering again.";

    /// <summary>
    /// What to ask the model once more after <paramref name="answer"/>, or <see langword="null"/> when it is in the
    /// language of the person's last question in <paramref name="conversation"/>.
    /// </summary>
    public static string? Asking(string answer, IReadOnlyList<ChatMessage> conversation)
    {
        var question = conversation.LastOrDefault(m => m.Role == ChatRole.User && !string.IsNullOrWhiteSpace(m.Text))?.Text;
        if (question is null) return null;
        if (Differs(answer, question)) return Note;
        var words = ForeignHanWords(answer, question, conversation);
        return words.Count == 0 ? null : FragmentNote(words);
    }

    /// <summary>Whether <paramref name="answer"/> is in a Latin script while <paramref name="question"/> is not.</summary>
    internal static bool Differs(string answer, string question)
    {
        var (askedLatin, askedOther) = Letters(question);
        if (askedOther == 0 || askedOther < askedLatin) return false;
        var (latin, other) = Letters(answer);
        return latin + other >= FewestLetters && latin >= (latin + other) * LatinShare;
    }

    /// <summary>At most this many words are named back — enough for the model to see which, short enough to stay a note.</summary>
    internal const int MostNamed = 5;

    /// <summary>
    /// Words in a question that ask for Han characters or another language on purpose — a translation, how a word is written
    /// in hanja, a Chinese or Japanese text. The answer is then not looked at.
    /// </summary>
    private static readonly string[] AskedFor = ["한자", "漢字", "중국어", "중문", "일본어", "일어", "번역", "中文", "日本語", "hanja", "chinese", "japanese", "translat"];

    /// <summary>
    /// The runs of Han characters in a Hangul answer to a Hangul question that are found nowhere in the conversation —
    /// not in what the person wrote and not in what the tools returned. Not looked at: a question with kana in it (Japanese,
    /// where Han characters are its own words), a question that asks for Han characters or another language
    /// (<see cref="AskedFor"/>), and an answer with kana in it. A run written in brackets right after a word, as hanja
    /// beside it («대한민국(大韓民國)»), is a gloss, not a fragment.
    /// </summary>
    internal static IReadOnlyList<string> ForeignHanWords(string answer, string question, IReadOnlyList<ChatMessage> conversation)
    {
        if (question.Any(IsKana) || !question.Any(IsHangul) || !answer.Any(IsHangul) || answer.Any(IsKana)) return [];
        if (AskedFor.Any(w => question.Contains(w, StringComparison.OrdinalIgnoreCase))) return [];
        var runs = HanRuns(answer).Where(r => r.Run.Length >= ShortestHanWord && !Glossed(answer, r.Start, r.Run.Length)).Select(r => r.Run).Distinct().ToList();
        if (runs.Count == 0) return [];
        var material = string.Join("\n", conversation.SelectMany(m => m.Contents).Select(c => c switch
        {
            TextContent t => t.Text,
            FunctionResultContent r => r.Result as string ?? r.Result?.ToString(),
            _ => null,
        }).Where(t => !string.IsNullOrEmpty(t)));
        return runs.Where(r => !material.Contains(r, StringComparison.Ordinal)).Take(MostNamed).ToList();
    }

    // A run that is the whole of a bracket right after a letter: «대한민국(大韓民國)».
    private static bool Glossed(string text, int start, int length)
    {
        var end = start + length;
        return start >= 2 && text[start - 1] is '(' or '（' && char.IsLetter(text[start - 2])
            && end < text.Length && text[end] is ')' or '）';
    }

    private static IEnumerable<(string Run, int Start)> HanRuns(string text)
    {
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var han = i < text.Length && IsHan(text[i]);
            if (han && start < 0) start = i;
            else if (!han && start >= 0) { yield return (text[start..i], start); start = -1; }
        }
    }

    private static bool IsHan(char c) => c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿' or >= '豈' and <= '﫿';

    private static bool IsHangul(char c) => c is >= '가' and <= '힣' or >= 'ᄀ' and <= 'ᇿ' or >= '㄰' and <= '㆏';

    private static bool IsKana(char c) => c is >= '぀' and <= 'ヿ';

    // Letters of the Latin script, and letters of any other script.
    private static (int Latin, int Other) Letters(string text)
    {
        int latin = 0, other = 0;
        foreach (var c in text)
        {
            if (!char.IsLetter(c)) continue;
            if (c < 'ɐ' || c is >= 'Ḁ' and <= 'ỿ') latin++;
            else other++;
        }
        return (latin, other);
    }
}
