using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Bohm.Runtime.Adoption;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// The person's name for a field of an application's records, for telling the person what goes with it: the name kept with the
/// application (<see cref="PersonNames"/>), else the label the page puts on the control that writes that field (its <c>&lt;label&gt;</c>,
/// <c>aria-label</c> or <c>placeholder</c>), else the header of the table column the page's script draws it in (the fields drawn into
/// cells, in the order the script writes them, take the headers in order); null when none is found — the field's own name is shown then.
/// </summary>
internal sealed partial class FieldLabels(IReadOnlyList<RememberedKind> kinds, string html)
{
    private const int MaxLabel = 40;
    private readonly Lazy<IHtmlDocument> _page = new(() => new HtmlParser().ParseDocument(html));

    public string? Of(string collection, string field)
    {
        if (PersonNames.For(kinds, collection)?.Fields.FirstOrDefault(f => f.Key == field).Value is { Length: > 0 } kept && kept != field) return kept;
        var wanted = Plain(field);
        if (wanted.Length == 0) return null;
        foreach (var control in _page.Value.QuerySelectorAll("input, select, textarea"))
        {
            if (control is IHtmlInputElement { Type: "hidden" or "submit" or "button" or "reset" }) continue;
            var names = new[] { control.Id, control.GetAttribute("name"), control.GetAttribute("data-field"), control.GetAttribute("data-key") };
            if (!names.Any(n => n is not null && (Plain(n) == wanted || Bare(Plain(n)) == wanted))) continue;
            if (LabelOf(control) is { } label) return label;
        }

        return _columns.Value.TryGetValue(wanted, out var header) ? header : null;
    }

    // The fields a script writes into table cells (`'<td>' + esc(l.day)`), in the order written, laid on the headers in order.
    private readonly Lazy<Dictionary<string, string>> _columns = new(() =>
    {
        var page = new HtmlParser().ParseDocument(html);
        var headers = page.QuerySelectorAll("thead th, tr:first-child th").Select(h => Clean(h.TextContent)).ToList();
        var columns = new Dictionary<string, string>(StringComparer.Ordinal);
        if (headers.Count == 0) return columns;
        var script = string.Concat(page.QuerySelectorAll("script:not([src])").Select(e => e.TextContent));
        var order = new List<string>();
        foreach (Match cell in Cell().Matches(script))
        {
            var field = Plain(cell.Groups[1].Value);
            if (order.Contains(field)) break;   // the same row drawn again
            order.Add(field);
        }

        for (var i = 0; i < order.Count && i < headers.Count; i++)
            if (headers[i] is { } header) columns.TryAdd(order[i], header);
        return columns;
    });

    /// <summary>Whether <paramref name="field"/> is named as what an application keeps for itself — an id, a time stamp — which says nothing to a person when the page has no name for it.</summary>
    public static bool IsBookkeeping(string field) => Plain(field) is "id" or "uuid" or "guid" or "key" or "at" or "ts" or "timestamp"
        or "created" or "createdat" or "createdon" or "updated" or "updatedat" or "updatedon" or "modified" or "modifiedat" or "savedat" or "addedat";

    private string? LabelOf(IElement control)
    {
        var labelled = control.Id is { Length: > 0 } id ? _page.Value.QuerySelectorAll("label").FirstOrDefault(l => l.GetAttribute("for") == id) : null;
        labelled ??= control.Closest("label");
        var text = labelled is null ? null : Clean(string.Concat(labelled.ChildNodes.Where(n => n is not IHtmlInputElement and not IHtmlSelectElement and not IHtmlTextAreaElement).Select(n => n.TextContent)));
        text ??= Clean(control.GetAttribute("aria-label")) ?? Clean(control.GetAttribute("placeholder"));
        return text;
    }

    private static string? Clean(string? text)
    {
        if (text is null) return null;
        var cleaned = Spaces().Replace(text, " ").Trim().TrimEnd(':', '*', '：').Trim();
        return cleaned.Length is > 0 and <= MaxLabel ? cleaned : null;
    }

    // A control named for its field with a common prefix or suffix: «book-input», «inputBook», «f_book».
    private static string Bare(string name)
    {
        foreach (var affix in Affixes)
        {
            if (name.Length > affix.Length && name.EndsWith(affix, StringComparison.Ordinal)) return name[..^affix.Length];
            if (name.Length > affix.Length && name.StartsWith(affix, StringComparison.Ordinal)) return name[affix.Length..];
        }

        return name;
    }

    private static readonly string[] Affixes = ["input", "field", "select", "text", "box", "in", "f"];

    private static string Plain(string name) => new([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // A cell opened and a property written into it: `<td>' + esc(l.day)`, `<td>${row.day}`, `<td>' + l['day']`.
    [GeneratedRegex(@"<td[^>]*>\s*(?:['\x22`]\s*\+\s*|\$\{)\s*(?:[A-Za-z_$][\w$]*\()?\s*[A-Za-z_$][\w$]*(?:\.|\[['\x22])([A-Za-z_$][\w$]*)")]
    private static partial Regex Cell();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
