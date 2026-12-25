namespace Rystem.CommunicationServices.Business.Templates;

public enum TemplateMarkerKind { Output, BlockOpen, BlockElse, BlockClose }

/// <summary>Where one template tag stands in the HTML being analyzed, which holds a marker instead of the tag.
/// Tag is its source, written back into derived text.</summary>
public sealed record TemplateMarker(int Start, int Length, TemplateMarkerKind Kind, string Tag);

public enum TemplateHtmlPositionKind { Text, AttributeValue, UnquotedValue, Tag, Comment, RawText, Ambiguous }

/// <summary>How a mail client reads the place of one marker. Value is the whole raw attribute value and Offset the
/// marker's start inside it; AttributeId tells two attribute values apart.</summary>
public sealed record TemplateHtmlPosition(TemplateHtmlPositionKind Kind, string Element = "", string Attribute = "",
    int AttributeId = 0, string Value = "", int Offset = 0);

/// <summary>UnsupportedAt is where markup begins that cannot be analyzed reliably.</summary>
public sealed record TemplateHtmlInspection(IReadOnlyList<TemplateHtmlPosition> Positions, int? UnsupportedAt,
    IReadOnlyList<string> Warnings);

public interface ITemplateHtmlInspector
{
    TemplateHtmlInspection Inspect(string html, IReadOnlyList<TemplateMarker> markers);
    /// <summary>A plain text template source with the same placeholders and blocks.</summary>
    string DeriveText(string html, IReadOnlyList<TemplateMarker> markers);
}
