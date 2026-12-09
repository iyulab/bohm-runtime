using System.IO.Compression;
using System.Text;
using Bohm.Runtime.Host.Agent;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// Reading a downloaded document's text on this computer. Each file is made here, in the shape its format requires and
/// no more — no document from elsewhere is kept as a fixture.
/// </summary>
public sealed class DocumentTextTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("bohm-doc-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_word_document_is_read_with_its_table()
    {
        var path = Write("minutes.docx", Docx(
            "<w:p><w:r><w:t>Meeting minutes 회의록</w:t></w:r></w:p>" +
            "<w:tbl><w:tr><w:tc><w:p><w:r><w:t>Name</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>Amount</w:t></w:r></w:p></w:tc></w:tr>" +
            "<w:tr><w:tc><w:p><w:r><w:t>Kim</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>12</w:t></w:r></w:p></w:tc></w:tr></w:tbl>"));

        var read = await DocumentText.ReadAsync(path, 0, CancellationToken.None);

        Assert.Null(read.Failure);
        Assert.Equal("docx", read.Format);
        Assert.Contains("Meeting minutes 회의록", read.Text);
        Assert.Matches(@"\|\s*Kim\s*\|\s*12\s*\|", read.Text);
        Assert.Null(read.Next);
    }

    [Fact]
    public async Task An_hwpx_document_is_read_section_by_section()
    {
        var path = Write("notice.hwpx", Hwpx("첫째 절 내용", "둘째 절 내용"));

        var read = await DocumentText.ReadAsync(path, 0, CancellationToken.None);

        Assert.Null(read.Failure);
        Assert.Equal("hwpx", read.Format);
        Assert.True(read.Text.IndexOf("첫째 절 내용", StringComparison.Ordinal) < read.Text.IndexOf("둘째 절 내용", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pdf_is_read()
    {
        var path = Write("report.pdf", Pdf("Quarterly report"));

        var read = await DocumentText.ReadAsync(path, 0, CancellationToken.None);

        Assert.Null(read.Failure);
        Assert.Contains("Quarterly report", read.Text);
    }

    [Theory]
    [InlineData("cut.docx")]
    [InlineData("cut.pdf")]
    [InlineData("cut.hwpx")]
    [InlineData("empty.docx")]
    [InlineData("empty.pdf")]
    [InlineData("empty.hwp")]
    [InlineData("noise.xlsx")]
    [InlineData("noise.hwp")]
    public async Task A_damaged_file_gives_no_text_and_says_why_and_this_process_goes_on(string name)
    {
        byte[] bytes = name switch
        {
            "cut.docx" => Docx("<w:p><w:r><w:t>x</w:t></w:r></w:p>")[..200],
            "cut.pdf" => Pdf("x")[..120],
            "cut.hwpx" => Hwpx("x")[..150],
            _ when name.StartsWith("empty", StringComparison.Ordinal) => [],
            _ => Noise(4096),
        };
        var path = Write(name, bytes);

        var read = await DocumentText.ReadAsync(path, 0, CancellationToken.None);

        // A cut PDF may still parse — its index is rebuilt — but nothing it shows is left: no text, said so.
        Assert.True(read.Failure is "unreadable" or "no-text", read.Failure);
        Assert.Equal("", read.Text);
    }

    [Fact]
    public async Task A_word_document_under_another_formats_name_is_unreadable_not_read_as_that_format()
    {
        var path = Write("renamed.hwp", Docx("<w:p><w:r><w:t>x</w:t></w:r></w:p>"));

        Assert.Equal("unreadable", (await DocumentText.ReadAsync(path, 0, CancellationToken.None)).Failure);
    }

    [Fact]
    public async Task Formats_it_does_not_read_and_files_over_the_limit_are_not_parsed()
    {
        Assert.Equal("unsupported", (await DocumentText.ReadAsync(Write("photo.png", Noise(64)), 0, CancellationToken.None)).Failure);
        Assert.Equal("missing", (await DocumentText.ReadAsync(Path.Combine(_folder, "gone.pdf"), 0, CancellationToken.None)).Failure);

        var big = Path.Combine(_folder, "big.pdf");
        using (var file = File.Create(big)) file.SetLength(DocumentText.MaxBytes + 1);
        Assert.Equal("too-large", (await DocumentText.ReadAsync(big, 0, CancellationToken.None)).Failure);
    }

    [Fact]
    public void A_long_text_comes_in_parts_that_say_where_the_next_starts()
    {
        var text = new string('a', DocumentText.PartChars) + new string('b', 10);

        var first = DocumentText.Part(text, "pdf", 0);
        var second = DocumentText.Part(text, "pdf", first.Next!.Value);
        var past = DocumentText.Part(text, "pdf", text.Length + 5);

        Assert.Equal((0, DocumentText.PartChars, DocumentText.PartChars + 10), (first.From, first.Next, first.Total));
        Assert.Equal(new string('b', 10), second.Text);
        Assert.Null(second.Next);
        Assert.Equal(("", (int?)null), (past.Text, past.Next));
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Noise(int length)
    {
        var bytes = new byte[length];
        new Random(7).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in entries)
                using (var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)))
                    writer.Write(text);
        return memory.ToArray();
    }

    private static byte[] Docx(string body) => Zip(
        ("[Content_Types].xml", """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>"""),
        ("_rels/.rels", """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>"""),
        ("word/document.xml", $"""<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>{body}</w:body></w:document>"""));

    private static byte[] Hwpx(params string[] sections)
    {
        var items = string.Concat(sections.Select((_, i) => $"""<opf:item id="section{i}" href="Contents/section{i}.xml" media-type="application/xml"/>"""));
        var spine = string.Concat(sections.Select((_, i) => $"""<opf:itemref idref="section{i}" linear="yes"/>"""));
        return Zip([
            ("Contents/content.hpf", $"""<?xml version="1.0" encoding="UTF-8"?><opf:package xmlns:opf="http://www.idpf.org/2007/opf/"><opf:manifest><opf:item id="header" href="Contents/header.xml" media-type="application/xml"/>{items}</opf:manifest><opf:spine><opf:itemref idref="header" linear="yes"/>{spine}</opf:spine></opf:package>"""),
            ("Contents/header.xml", """<?xml version="1.0" encoding="UTF-8"?><hh:head xmlns:hh="http://www.hancom.co.kr/hwpml/2011/head"><hh:refList><hh:fontList count="0"/><hh:charPrList count="0"/><hh:paraPrList count="0"/><hh:styleList count="0"/></hh:refList></hh:head>"""),
            .. sections.Select((text, i) => ($"Contents/section{i}.xml", $"""<?xml version="1.0" encoding="UTF-8"?><hs:sec xmlns:hs="http://www.hancom.co.kr/hwpml/2011/section" xmlns:hp="http://www.hancom.co.kr/hwpml/2011/paragraph"><hp:p><hp:run><hp:t>{text}</hp:t></hp:run></hp:p></hs:sec>""")),
        ]);
    }

    /// <summary>A one-page PDF showing <paramref name="text"/> in a standard font, its cross-reference table counted here.</summary>
    private static byte[] Pdf(string text)
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {("BT /F1 24 Tf 72 700 Td (" + text + ") Tj ET").Length} >>\nstream\nBT /F1 24 Tf 72 700 Td ({text}) Tj ET\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(System.Globalization.CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append(System.Globalization.CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append(System.Globalization.CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        pdf.Append(System.Globalization.CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    [Fact]
    public async Task Plain_text_files_are_read_as_they_are_in_utf8_or_a_legacy_code_page()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var utf8 = Path.Combine(dir.FullName, "stats.csv");
            await File.WriteAllTextAsync(utf8, "region,count\nSeoul,6\n");
            var read = await DocumentText.ReadAsync(utf8, 0, CancellationToken.None);
            Assert.Null(read.Failure);
            Assert.Equal("csv", read.Format);
            Assert.Equal("region,count\nSeoul,6\n", read.Text);

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var legacy = Path.Combine(dir.FullName, "list.txt");
            await File.WriteAllBytesAsync(legacy, System.Text.Encoding.GetEncoding(949).GetBytes("\uC11C\uC6B8,6"));
            Assert.Equal("\uC11C\uC6B8,6", (await DocumentText.ReadAsync(legacy, 0, CancellationToken.None)).Text);

            var empty = Path.Combine(dir.FullName, "empty.tsv");
            await File.WriteAllTextAsync(empty, "  \n");
            Assert.Equal("no-text", (await DocumentText.ReadAsync(empty, 0, CancellationToken.None)).Failure);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
