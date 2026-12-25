using System.Globalization;
using System.Net;
using System.Text;
using MimeKit.Text;
using Rystem.CommunicationServices.Business.Templates;

namespace Rystem.CommunicationServices.Infrastructures.Templates;

/// <summary>Reports where each marker stands. The strict scanner decides, and MimeKit's tokenizer must agree that
/// an admitted marker is in text or in that attribute; a disagreement is ambiguous.</summary>
public sealed class MimeKitTemplateHtmlInspector : ITemplateHtmlInspector
{
    public TemplateHtmlInspection Inspect(string html, IReadOnlyList<TemplateMarker> markers)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(markers);
        var scan = HtmlScanner.Scan(html);
        var positions = new TemplateHtmlPosition[markers.Count];
        Array.Fill(positions, new(TemplateHtmlPositionKind.Tag));
        var warnings = new List<string>();
        var attributeId = 0;
        var marker = 0;
        foreach (var piece in scan.Pieces)
        {
            while (marker < markers.Count && markers[marker].Start < piece.Start) marker++;
            if (piece.Kind == HtmlPieceKind.StartTag) Warn(html, piece, warnings);
            for (var i = marker; i < markers.Count && markers[i].Start < piece.End; i++)
            {
                var start = markers[i].Start;
                var inside = start + markers[i].Length <= piece.End;
                switch (piece.Kind)
                {
                    case HtmlPieceKind.Text when inside:
                        positions[i] = new(TemplateHtmlPositionKind.Text);
                        break;
                    case HtmlPieceKind.Comment:
                        positions[i] = new(TemplateHtmlPositionKind.Comment);
                        break;
                    case HtmlPieceKind.RawText:
                        positions[i] = new(TemplateHtmlPositionKind.RawText);
                        break;
                    case HtmlPieceKind.StartTag or HtmlPieceKind.EndTag:
                        for (var a = 0; a < piece.Attributes!.Count; a++)
                        {
                            var attribute = piece.Attributes[a];
                            if (start < attribute.Start || start >= attribute.End) continue;
                            positions[i] = !attribute.Quoted ? new(TemplateHtmlPositionKind.UnquotedValue)
                                : piece.Kind == HtmlPieceKind.EndTag ? new(TemplateHtmlPositionKind.Tag)
                                : new(TemplateHtmlPositionKind.AttributeValue, piece.Name, attribute.Name, attributeId + a,
                                    html[attribute.Start..attribute.End], start - attribute.Start);
                        }
                        break;
                }
            }
            attributeId += piece.Attributes?.Count ?? 0;
        }
        Confirm(html, positions);
        return new(positions, scan.Unsupported, warnings.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static void Confirm(string html, TemplateHtmlPosition[] positions)
    {
        if (!positions.Any(x => x.Kind is TemplateHtmlPositionKind.Text or TemplateHtmlPositionKind.AttributeValue)) return;
        var inText = new HashSet<int>();
        var inAttribute = new HashSet<(int, string, string)>();
        var data = new StringBuilder();
        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader) { DecodeCharacterReferences = false, IgnoreTruncatedTags = false };
        while (tokenizer.ReadNextToken(out var token))
        {
            if (token.Kind == HtmlTokenKind.Data && token is HtmlDataToken text)
            {
                data.Append(text.Data);
                continue;
            }
            Drain();
            if (token is not HtmlTagToken tag || tag.IsEndTag) continue;
            foreach (var attribute in tag.Attributes)
                foreach (var index in Markers(attribute.Value ?? ""))
                    inAttribute.Add((index, tag.Name.ToLowerInvariant(), attribute.Name.ToLowerInvariant()));
        }
        Drain();
        for (var i = 0; i < positions.Length; i++)
        {
            var position = positions[i];
            if (position.Kind == TemplateHtmlPositionKind.Text && !inText.Contains(i) ||
                position.Kind == TemplateHtmlPositionKind.AttributeValue &&
                !inAttribute.Contains((i, position.Element, position.Attribute)))
                positions[i] = new(TemplateHtmlPositionKind.Ambiguous);
        }

        void Drain()
        {
            foreach (var index in Markers(data.ToString())) inText.Add(index);
            data.Clear();
        }
    }

    /// <summary>The numbers of the whole markers in a string.</summary>
    private static IEnumerable<int> Markers(string value)
    {
        for (var at = value.IndexOf('\u0001'); at >= 0;)
        {
            var end = value.IndexOf('\u0001', at + 1);
            if (end < 0) yield break;
            if (at > 0 && value[at - 1] == 'q' && value.AsSpan(end + 1).StartsWith(" q") &&
                int.TryParse(value.AsSpan(at + 1, end - at - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                yield return index;
            at = value.IndexOf('\u0001', end + 1);
        }
    }

    private static void Warn(string html, HtmlPiece tag, List<string> warnings)
    {
        var warning = tag.Name switch
        {
            "script" => "script",
            "form" => "form",
            "iframe" or "frame" or "frameset" => "frame",
            "object" or "embed" or "applet" => "object",
            _ => null
        };
        if (warning is not null) warnings.Add(warning);
        foreach (var attribute in tag.Attributes!)
            if (attribute.Name is "href" or "src" or "background" &&
                html.AsSpan(attribute.Start, attribute.End - attribute.Start).Trim()
                    .StartsWith("http:", StringComparison.OrdinalIgnoreCase))
                warnings.Add("http_link");
    }

    public string DeriveText(string html, IReadOnlyList<TemplateMarker> markers) =>
        HtmlText.Derive(html, HtmlScanner.Scan(html).Pieces, markers);
}
