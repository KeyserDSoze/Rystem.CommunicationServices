using System.Net;
using System.Text;
using Rystem.CommunicationServices.Business.Templates;

namespace Rystem.CommunicationServices.Infrastructures.Templates;

/// <summary>Writes the visible text of HTML as a text template: block elements become line breaks, links are written
/// as "label (url)", and placeholders and blocks in element text are kept.</summary>
internal sealed class HtmlText
{
    private readonly record struct Segment(string Value, bool Tag);
    private sealed record Anchor(string Raw, int Start, int[] Blocks, IReadOnlyList<Segment> Href);

    private readonly string html;
    private readonly IReadOnlyList<TemplateMarker> markers;
    private readonly List<Segment> segments = [];
    private Anchor? anchor;
    private readonly List<int> blocks = [];
    private int marker, breaks, preformatted;
    private bool space;
    // Where the first block opened since the last content, and the line breaks that were wanted before it.
    private (int Index, int Breaks)? opened;

    private HtmlText(string html, IReadOnlyList<TemplateMarker> markers)
    {
        this.html = html;
        this.markers = markers;
    }

    public static string Derive(string html, IReadOnlyList<HtmlPiece> pieces, IReadOnlyList<TemplateMarker> markers)
    {
        var writer = new HtmlText(html, markers);
        foreach (var piece in pieces) writer.Write(piece);
        writer.Link();
        return writer.Source();
    }

    private void Write(HtmlPiece piece)
    {
        switch (piece.Kind)
        {
            case HtmlPieceKind.Text:
                Text(piece.Start, piece.End);
                break;
            case HtmlPieceKind.StartTag:
                Start(piece);
                break;
            case HtmlPieceKind.EndTag:
                End(piece.Name);
                break;
        }
    }

    private void Start(HtmlPiece tag)
    {
        switch (tag.Name)
        {
            case "br":
                breaks = Math.Min(2, breaks + 1);
                space = false;
                break;
            case "hr":
                Break(2);
                Add(new("---", false));
                Break(2);
                break;
            case "li":
                Break(1);
                Add(new("- ", false));
                break;
            case "tr":
                Break(1);
                break;
            case "td" or "th":
                space = true;
                break;
            case "img":
                if (Value(tag, "alt") is { } alt) Text(alt.Start, alt.End);
                break;
            case "a":
                // Links do not nest: a new one ends the previous one.
                Link();
                if (Value(tag, "href") is { } href)
                    anchor = new(html[href.Start..href.End], segments.Count, blocks.ToArray(),
                        Split(href.Start, href.End).Select(x => x.Tag ? x : new(WebUtility.HtmlDecode(x.Value), false)).ToArray());
                break;
            default:
                if (IsParagraph(tag.Name)) Break(2);
                if (tag.Name == "pre") preformatted++;
                break;
        }
    }

    /// <summary>Writes the target of the open link after its label.</summary>
    private void Link()
    {
        if (anchor is not { } link) return;
        anchor = null;
        // A link opened in one block and closed outside it has no single place for its target.
        if (link.Raw.Length == 0 || link.Raw.StartsWith('#') || !link.Blocks.SequenceEqual(blocks)) return;
        var target = string.Concat(link.Href.Select(x => x.Value)).Trim();
        var label = string.Concat(segments.Skip(link.Start).Select(x => x.Value)).Trim();
        if (target.Length == 0 || label == target) return;
        if (label.Length == 0)
        {
            foreach (var part in link.Href) Add(part);
            return;
        }
        // Right after the label, before any space or line break that follows it.
        segments.Add(new(" (", false));
        segments.AddRange(link.Href);
        segments.Add(new(")", false));
    }

    private void End(string name)
    {
        if (name == "a")
        {
            Link();
            return;
        }
        if (name is "li" or "tr") Break(1);
        else if (IsParagraph(name)) Break(2);
        if (name == "pre" && preformatted > 0) preformatted--;
    }

    private static bool IsParagraph(string name) => name is "p" or "div" or "table" or "ul" or "ol" or "blockquote" or "pre"
        or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "section" or "article" or "header" or "footer" or "center";

    private static HtmlAttribute? Value(HtmlPiece tag, string name) => tag.Attributes!.FirstOrDefault(x => x.Name == name);

    private void Break(int count)
    {
        breaks = Math.Max(breaks, count);
        space = false;
    }

    /// <summary>The literal and tag parts of a range of the source.</summary>
    private IEnumerable<Segment> Split(int start, int end)
    {
        foreach (var item in markers.Where(x => x.Start >= start && x.Start < end))
        {
            if (item.Start > start) yield return new(html[start..item.Start], false);
            yield return new(item.Tag, true);
            start = item.Start + item.Length;
        }
        if (end > start) yield return new(html[start..end], false);
    }

    private void Text(int start, int end)
    {
        while (marker < markers.Count && markers[marker].Start < start) marker++;
        var at = start;
        for (var i = marker; i < markers.Count && markers[i].Start < end; i++)
        {
            Literal(html.AsSpan(at, markers[i].Start - at));
            Tag(markers[i]);
            at = markers[i].Start + markers[i].Length;
        }
        Literal(html.AsSpan(at, end - at));
    }

    private void Literal(ReadOnlySpan<char> value)
    {
        if (preformatted > 0)
        {
            // A line break right after the opening tag is not part of the content.
            if (value.StartsWith("\n") && (segments.Count == 0 || breaks > 0)) value = value[1..];
            if (value.Length > 0) Add(new(Decode(value), false));
            return;
        }
        while (value.Length > 0)
        {
            var length = value.IndexOfAny(" \t\n");
            if (length < 0) length = value.Length;
            if (length > 0)
            {
                Add(new(Decode(value[..length]), false));
                value = value[length..];
            }
            else
            {
                space = true;
                value = value[1..];
            }
        }
    }

    private static string Decode(ReadOnlySpan<char> value) =>
        new string([.. WebUtility.HtmlDecode(value.ToString())
            .Where(c => !char.IsControl(c) || c is '\n' or '\t')]).Replace('\u00a0', ' ');

    private void Tag(TemplateMarker tag)
    {
        switch (tag.Kind)
        {
            case TemplateMarkerKind.Output:
                Add(new(tag.Tag, true));
                break;
            case TemplateMarkerKind.BlockOpen:
                // Line breaks are decided by what comes inside, so that a list does not repeat its own margin.
                if (breaks == 0) Space();
                opened = opened is { } first ? (first.Index, Math.Max(first.Breaks, breaks)) : (segments.Count, breaks);
                breaks = 0;
                space = false;
                blocks.Add(tag.Start);
                segments.Add(new(tag.Tag, true));
                break;
            default:
                // A closing tag leaves pending line breaks for what follows the block.
                if (breaks == 0) Space();
                if (opened is { } pending) breaks = Math.Max(breaks, pending.Breaks);
                opened = null;
                if (tag.Kind == TemplateMarkerKind.BlockClose && blocks.Count > 0) blocks.RemoveAt(blocks.Count - 1);
                segments.Add(new(tag.Tag, true));
                break;
        }
    }

    private void Space()
    {
        if (space && segments.Count > 0 && segments[^1].Value is [.., not (' ' or '\n')]) segments.Add(new(" ", false));
        space = false;
    }

    private void Add(Segment segment)
    {
        if (opened is { } block)
        {
            if (block.Breaks > breaks && block.Index > 0)
                segments.Insert(block.Index, new(new string('\n', block.Breaks - breaks), false));
            opened = null;
        }
        if (breaks > 0)
        {
            if (segments.Count > 0) segments.Add(new(new string('\n', breaks), false));
            breaks = 0;
            space = false;
        }
        else Space();
        segments.Add(segment);
    }

    /// <summary>Literal braces from the HTML must not become tags.</summary>
    private string Source()
    {
        var source = new StringBuilder();
        var literal = new StringBuilder();
        foreach (var segment in segments)
        {
            if (!segment.Tag)
            {
                literal.Append(segment.Value);
                continue;
            }
            Flush(beforeTag: true);
            source.Append(segment.Value);
        }
        Flush(beforeTag: false);
        return source.ToString().Trim(' ', '\n', '\t');

        void Flush(bool beforeTag)
        {
            if (literal.Length == 0) return;
            var last = literal[^1];
            source.Append(literal.Replace("{{", "\\{{"));
            if (beforeTag && last is '{' or '\\') source.Append(' ');
            literal.Clear();
        }
    }
}
