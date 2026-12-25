namespace Bohm.Runtime.Host.Agent;

/// <summary>
/// Notices an answer that has stopped being one: the same few characters over and over («««««…). A model now and then falls
/// into this after a long piece of work and goes on until its output limit — the person waits, and gets thousands of
/// characters of nothing. The text is looked at as it comes; the request is ended there and the repeated tail left out.
/// What was written before it stands when it is a finished answer, and otherwise the turn is asked once more with <see cref="Note"/>.
/// </summary>
internal static class Runaway
{
    /// <summary>The longest piece looked for.</summary>
    internal const int LongestPiece = 40;

    /// <summary>A tail repeating this long is not an answer any more.</summary>
    internal const int Limit = 400;

    /// <summary>The same for what an answer may well repeat — a drawn line, the rule of a wide table, a row of zeros in code.</summary>
    internal const int LooseLimit = 4000;

    /// <summary>A piece of several characters has to come at least this many times.</summary>
    internal const int FewestTimes = 12;

    /// <summary>How much new text there is between two looks.</summary>
    internal const int Step = 64;

    internal const string Note =
        "Your answer above broke off: the same characters came over and over. " +
        "Write the answer again from the results you have, short and complete, in the language of the question. " +
        "Answer only the person: say nothing about this message, about the repetition or about answering again.";

    /// <summary>Where the repeated tail of <paramref name="text"/> starts, or -1 when it does not end in one.</summary>
    public static int Start(System.Text.StringBuilder text)
    {
        if (text.Length < Limit) return -1;
        // The end of the text is all that is looked at, however long the answer is.
        var from = Math.Max(0, text.Length - LooseLimit - LongestPiece);
        var tail = text.ToString(from, text.Length - from);
        for (var piece = 1; piece <= LongestPiece; piece++)
        {
            var at = tail.Length - 1;
            while (at >= piece && tail[at] == tail[at - piece]) at--;
            var start = at - piece + 1;
            var length = tail.Length - start;
            if (length < Math.Max(Limit, piece * FewestTimes)) continue;
            var loose = tail.AsSpan(tail.Length - piece).IndexOfAnyExcept(Drawn) < 0 || InCode(text, from + start);
            if (length < (loose ? LooseLimit : Limit)) continue;
            // It may start before what was looked at.
            var first = from + start;
            while (first > 0 && text[first - 1] == text[first - 1 + piece]) first--;
            return first;
        }

        return -1;
    }

    /// <summary>Whether <paramref name="text"/> ends as a finished answer does, not in the middle of a sentence.</summary>
    public static bool Finished(string text)
    {
        var end = text.AsSpan().TrimEnd().TrimEnd("*_`\"'”’»」』)]");
        return end.Length > 0 && ".!?。！？…|".Contains(end[^1], StringComparison.Ordinal);
    }

    private static readonly System.Buffers.SearchValues<char> Drawn = System.Buffers.SearchValues.Create(" \t\r\n-=_.|:+*~#·•─━═—–");

    // An odd number of fences before the tail: it stands inside a code block.
    private static bool InCode(System.Text.StringBuilder text, int before)
    {
        var fences = 0;
        var head = text.ToString(0, before);
        for (var i = head.IndexOf("```", StringComparison.Ordinal); i >= 0; i = head.IndexOf("```", i + 3, StringComparison.Ordinal)) fences++;
        return fences % 2 == 1;
    }
}
