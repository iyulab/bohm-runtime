namespace Bohm.Runtime.Host.Agent;

/// <summary>What reading a document gave: a part of its text, or why there is none.</summary>
/// <param name="Text">The part read, in Markdown (tables as tables); empty when <paramref name="Failure"/> is set.</param>
/// <param name="Format">The format read: <c>docx</c>, <c>xlsx</c>, <c>pptx</c>, <c>pdf</c>, <c>hwp</c>, <c>hwpx</c>, or plain text
/// (<c>csv</c>, <c>tsv</c>, <c>txt</c>, <c>md</c>, <c>json</c>).</param>
/// <param name="From">Where this part starts, in characters of the whole text.</param>
/// <param name="Next">Where the next part starts, when the text goes on; otherwise <see langword="null"/>.</param>
/// <param name="Total">The whole text's length in characters.</param>
/// <param name="Failure">
/// Why nothing was read: <c>unsupported</c> (not a format this reads), <c>too-large</c>, <c>encrypted</c> (it needs a password),
/// <c>unreadable</c> (damaged, or not what its name says), <c>no-text</c> (it reads but holds no text — a scan, or emptied by
/// damage), <c>timed-out</c>, <c>missing</c> or <c>unavailable</c> (this computer's reader for the format did not load).
/// </param>
internal sealed record DocumentRead(string Text, string Format, int From, int? Next, int Total, string? Failure = null);

/// <summary>
/// The text of a document file — the formats people attach and download at work — read on this computer by the native
/// parsers. A damaged file is the parser's error, never this process's end: each reports it as an exception
/// (truncated, zero-length, random and corrupted files were tried). A read that takes too long is given up on.
/// </summary>
internal static class DocumentText
{
    /// <summary>The largest file read — beyond it the text is rarely what a question needs and parsing takes long.</summary>
    public const long MaxBytes = 50L * 1024 * 1024;

    /// <summary>Characters in one part — the same amount a web page's part holds.</summary>
    public const int PartChars = 20_000;

    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    private static readonly Dictionary<string, string> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = "docx", [".xlsx"] = "xlsx", [".pptx"] = "pptx", [".pdf"] = "pdf", [".hwp"] = "hwp", [".hwpx"] = "hwpx",
        [".csv"] = "csv", [".tsv"] = "tsv", [".txt"] = "txt", [".md"] = "md", [".json"] = "json",
    };

    /// <summary>Formats that are already text: read as they are, with no parser.</summary>
    private static readonly HashSet<string> PlainText = ["csv", "tsv", "txt", "md", "json"];

    /// <summary>
    /// Legacy code pages tried, in order, for plain text that is not UTF-8 — spreadsheets saved by older office software
    /// still write the system's code page. Each is tried strictly; the last accepts any bytes.
    /// </summary>
    private static readonly int[] LegacyCodePages = [949, 932, 936, 950, 1252];

    /// <summary>Whether a file by this name is one this reads.</summary>
    public static bool Reads(string path) => Formats.ContainsKey(Path.GetExtension(path));

    /// <summary>Reads the part of <paramref name="path"/>'s text that starts at <paramref name="from"/>.</summary>
    public static async Task<DocumentRead> ReadAsync(string path, int from, CancellationToken cancel)
    {
        if (!Formats.TryGetValue(Path.GetExtension(path), out var format)) return Failed("", "unsupported");
        var file = new FileInfo(path);
        if (!file.Exists) return Failed(format, "missing");
        if (file.Length > MaxBytes) return Failed(format, "too-large");

        var reading = Task.Run(() => Markdown(path, format), CancellationToken.None);
        var done = await Task.WhenAny(reading, Task.Delay(TimeLimit, cancel)).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (done != reading) return Failed(format, "timed-out");
        var (text, failure) = await reading.ConfigureAwait(false);
        if (failure is not null) return Failed(format, failure);
        return string.IsNullOrWhiteSpace(text) ? Failed(format, "no-text") : Part(text, format, from);
    }

    /// <summary>The part of a whole text starting at <paramref name="from"/> — at most <see cref="PartChars"/>.</summary>
    internal static DocumentRead Part(string text, string format, int from)
    {
        var start = Math.Clamp(from, 0, text.Length);
        var length = Math.Min(PartChars, text.Length - start);
        var end = start + length;
        return new DocumentRead(text.Substring(start, length), format, start, end < text.Length ? end : null, text.Length);
    }

    private static DocumentRead Failed(string format, string why) => new("", format, 0, null, 0, why);

    private static (string Text, string? Failure) Markdown(string path, string format)
    {
        try
        {
            if (PlainText.Contains(format)) return (Decode(File.ReadAllBytes(path)), null);
            return (format switch
            {
                "pdf" => Use(Unpdf.UnpdfDocument.ParseFile(path), d => d.ToMarkdown()),
                "hwp" or "hwpx" => Use(Unhwp.UnhwpDocument.ParseFile(path), d => d.ToMarkdown()),
                _ => Use(Undoc.UndocDocument.ParseFile(path), d => d.ToMarkdown()),
            }, null);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            // The parser's native library did not load (missing beside the runtime, or built for another system).
            return ("", "unavailable");
        }
        catch (Exception e) when (Encrypted(e))
        {
            return ("", "encrypted");
        }
        catch (Exception e) when (e is Unpdf.UnpdfException or Undoc.UndocException or Unhwp.UnhwpException or IOException or UnauthorizedAccessException)
        {
            return ("", "unreadable");
        }
    }

    /// <summary>The text of plain-text bytes: UTF-8 (with or without a byte order mark, or UTF-16 with one), else the first legacy code page that decodes them cleanly.</summary>
    internal static string Decode(byte[] bytes)
    {
        if (bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..] or [0xEF, 0xBB, 0xBF, ..])
        {
            using var reader = new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        try
        {
            return new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (System.Text.DecoderFallbackException)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            foreach (var page in LegacyCodePages)
            {
                try
                {
                    return System.Text.Encoding.GetEncoding(page, System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback).GetString(bytes);
                }
                catch (System.Text.DecoderFallbackException)
                {
                    // not this code page
                }
            }
            return System.Text.Encoding.Latin1.GetString(bytes);
        }
    }

    private static bool Encrypted(Exception e) => e switch
    {
        Unpdf.UnpdfException pdf => pdf.Kind == Unpdf.UnpdfErrorKind.Encrypted,
        Undoc.UndocException office => office.Kind == Undoc.UndocErrorKind.Encrypted,
        Unhwp.UnhwpException hwp => hwp.Kind is Unhwp.UnhwpErrorKind.Encrypted or Unhwp.UnhwpErrorKind.DistributionRestricted,
        _ => false,
    };

    private static string Use<T>(T document, Func<T, string> read) where T : IDisposable
    {
        using (document) return read(document);
    }
}
