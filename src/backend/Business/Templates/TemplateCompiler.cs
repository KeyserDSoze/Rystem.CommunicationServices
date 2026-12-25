using System.Globalization;
using System.Text;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Business.Templates;

public sealed record TemplateSource(string Subject, string? Html, string? Text)
{
    public override string ToString() => "TemplateSource [redacted]";
}

public sealed record TemplateCompileError(string Part, string Reason, int Line, int Column);
public sealed record TemplatePart(TemplateDocument Document, IReadOnlyList<TemplateEscape> Escapes);
public sealed record CompiledTemplate(TemplatePart Subject, TemplatePart? Html, TemplatePart? Text,
    IReadOnlyList<string> Variables, IReadOnlyList<string> Warnings)
{
    /// <summary>Variables repeated over with each.</summary>
    public IReadOnlyList<string> Lists { get; init; } = [];
    /// <summary>Variables that only decide whether a block appears.</summary>
    public IReadOnlyList<string> Flags { get; init; } = [];
}
public sealed record TemplateCompileResult(CompiledTemplate? Template, TemplateCompileError? Error);
public sealed record TemplateTextDerivation(string? Text, TemplateCompileError? Error);

/// <summary>Parses the three parts and chooses how each placeholder is written. HTML placeholders and blocks are
/// admitted only where an escaped value, or an omitted or repeated block, cannot change the markup.</summary>
public sealed class TemplateCompiler(ITemplateHtmlInspector inspector)
{
    // A marker stands for one tag while the HTML is analyzed. U+0001 cannot occur in a parsed source; the leading
    // letter shows a tag name being completed and the space shows an unquoted attribute value.
    private const string MarkerStart = "q\u0001";
    private static readonly HashSet<string> ForbiddenElements = new(StringComparer.Ordinal)
        { "script", "style", "meta", "base", "link", "object", "embed", "applet", "param" };
    private static readonly HashSet<string> ForbiddenAttributes = new(StringComparer.Ordinal)
        { "style", "srcdoc", "srcset", "imagesrcset", "data", "codebase", "classid", "archive", "longdesc", "usemap", "ping",
          "manifest", "profile", "icon", "lowsrc", "dynsrc", "xml:base", "http-equiv" };
    private static readonly HashSet<string> UrlAttributes = new(StringComparer.Ordinal)
        { "href", "src", "action", "formaction", "background", "poster", "cite", "xlink:href" };

    public TemplateCompileResult Compile(TemplateSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(source.Subject)) return Failed("subject", "empty_part", new(1, 1));
        if (string.IsNullOrEmpty(source.Html) && string.IsNullOrEmpty(source.Text))
            return Failed("text", "body_required", new(1, 1));

        var subject = TemplateParser.Parse(source.Subject, TemplateLimits.MaximumSubjectSourceBytes, singleLine: true);
        if (subject.Error is { } subjectError) return Failed("subject", subjectError);
        TemplatePart? html = null;
        IReadOnlyList<string> warnings = [];
        var variables = new List<string>(subject.Document!.Variables);
        if (!string.IsNullOrEmpty(source.Html))
        {
            var parsed = TemplateParser.Parse(source.Html, TemplateLimits.MaximumHtmlSourceBytes);
            if (parsed.Error is { } error) return Failed("html", error);
            var analyzed = Analyze(parsed.Document!);
            if (analyzed.Error is { } position) return new(null, position);
            html = new(parsed.Document!, analyzed.Escapes!);
            warnings = analyzed.Warnings!;
            variables.AddRange(parsed.Document!.Variables);
        }
        TemplatePart? text = null;
        if (!string.IsNullOrEmpty(source.Text))
        {
            var parsed = TemplateParser.Parse(source.Text, TemplateLimits.MaximumTextSourceBytes);
            if (parsed.Error is { } error) return Failed("text", error);
            text = Uniform(parsed.Document!, TemplateEscape.Text);
            variables.AddRange(parsed.Document!.Variables);
        }
        if (NearLimit(html) || NearLimit(text)) warnings = [.. warnings, "near_limit"];
        var all = variables.Distinct(StringComparer.Ordinal).ToArray();
        var documents = new[] { subject.Document, html?.Document, text?.Document }.OfType<TemplateDocument>().ToArray();
        var values = documents.SelectMany(x => x.Values).ToHashSet(StringComparer.Ordinal);
        var lists = documents.SelectMany(x => x.Lists).Distinct(StringComparer.Ordinal).ToArray();
        var flags = all.Where(name => !values.Contains(name) &&
            !all.Any(other => other.StartsWith(name + ".", StringComparison.Ordinal))).ToArray();
        return new(new(Uniform(subject.Document!, TemplateEscape.Subject), html, text, all, warnings)
        { Lists = lists, Flags = flags }, null);
    }

    /// <summary>The text part published for HTML that has none.</summary>
    public TemplateTextDerivation DeriveText(string html)
    {
        var parsed = TemplateParser.Parse(html, TemplateLimits.MaximumHtmlSourceBytes);
        if (parsed.Error is { } syntax) return new(null, new("html", syntax.Reason, syntax.Line, syntax.Column));
        if (Analyze(parsed.Document!).Error is { } position) return new(null, position);
        var marked = new Marked(parsed.Document!);
        var text = inspector.DeriveText(marked.Html, marked.Markers);
        var derived = TemplateParser.Parse(text, TemplateLimits.MaximumTextSourceBytes);
        if (derived.Error is { } error) return new(null, new("text", error.Reason, error.Line, error.Column));
        return HasContent(derived.Document!.Nodes)
            ? new(text, null) : new(null, new("text", "text_part_required", 1, 1));
    }

    private static bool HasContent(IReadOnlyList<TemplateNode> nodes) => nodes.Any(node => node switch
    {
        TemplateLiteral literal => !string.IsNullOrWhiteSpace(literal.Text),
        TemplateIf condition => HasContent(condition.Then) || HasContent(condition.Else ?? []),
        TemplateEach each => HasContent(each.Body),
        _ => true
    });

    private static TemplatePart Uniform(TemplateDocument document, TemplateEscape escape) =>
        new(document, Enumerable.Repeat(escape, document.Outputs).ToArray());

    private static bool NearLimit(TemplatePart? part) =>
        part is not null && LiteralBytes(part.Document.Nodes) > EmailSubmission.MaximumBodyBytes * 9 / 10;

    private static int LiteralBytes(IReadOnlyList<TemplateNode> nodes) => nodes.Sum(node => node switch
    {
        TemplateLiteral literal => Encoding.UTF8.GetByteCount(literal.Text),
        TemplateIf condition => LiteralBytes(condition.Then) + LiteralBytes(condition.Else ?? []),
        TemplateEach each => LiteralBytes(each.Body),
        _ => 0
    });

    private static TemplateCompileResult Failed(string part, string reason, TemplateMark mark) =>
        new(null, new(part, reason, mark.Line, mark.Column));

    private static TemplateCompileResult Failed(string part, TemplateSyntaxError error) =>
        new(null, new(part, error.Reason, error.Line, error.Column));

    private (TemplateEscape[]? Escapes, IReadOnlyList<string>? Warnings, TemplateCompileError? Error) Analyze(
        TemplateDocument document)
    {
        var marked = new Marked(document);
        var inspection = inspector.Inspect(marked.Html, marked.Markers);
        if (inspection.Positions.Count != marked.Markers.Count) throw new InvalidOperationException("Unreported marker.");
        var escapes = new TemplateEscape[document.Outputs];
        for (var i = 0; i < marked.Markers.Count; i++)
        {
            string? reason = null;
            if (marked.Markers[i].Kind == TemplateMarkerKind.Output)
                reason = Output(inspection.Positions[i], out escapes[marked.Slots[i]]);
            else if (marked.Markers[i].Kind == TemplateMarkerKind.BlockOpen)
                reason = Block(marked.Blocks[i].Select(x => inspection.Positions[x]).ToArray());
            if (reason is not null) return (null, null, Error(reason, marked.Marks[i]));
        }
        // Without tags there is nothing a different reading of the markup could expose.
        if (inspection.UnsupportedAt is { } at && marked.Markers.Count > 0)
            return (null, null, Error("unsupported_markup", marked.Locate(at)));
        return (escapes, inspection.Warnings, null);

        static TemplateCompileError Error(string reason, TemplateMark mark) => new("html", reason, mark.Line, mark.Column);
    }

    private static string Reason(TemplateHtmlPositionKind kind) => kind switch
    {
        TemplateHtmlPositionKind.Comment => "placeholder_in_comment",
        TemplateHtmlPositionKind.RawText => "placeholder_in_raw_text",
        TemplateHtmlPositionKind.UnquotedValue => "placeholder_unquoted_value",
        TemplateHtmlPositionKind.Ambiguous => "ambiguous_markup",
        _ => "placeholder_in_tag"
    };

    private static string? Forbidden(TemplateHtmlPosition position) =>
        ForbiddenElements.Contains(position.Element) ? "placeholder_in_forbidden_element"
        : position.Attribute.StartsWith("on", StringComparison.Ordinal) || ForbiddenAttributes.Contains(position.Attribute)
            ? "placeholder_in_forbidden_attribute" : null;

    private static string? Output(TemplateHtmlPosition position, out TemplateEscape escape)
    {
        escape = TemplateEscape.Html;
        if (position.Kind == TemplateHtmlPositionKind.Text) return null;
        if (position.Kind != TemplateHtmlPositionKind.AttributeValue) return Reason(position.Kind);
        if (Forbidden(position) is { } forbidden) return forbidden;
        if (!UrlAttributes.Contains(position.Attribute)) return null;

        var value = position.Value;
        var mailto = value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
        if (position.Offset == 0) escape = TemplateEscape.UrlStart;
        else if (value.StartsWith(MarkerStart, StringComparison.Ordinal)) escape = TemplateEscape.UrlPart;
        else if (mailto) escape = TemplateEscape.UrlPartMailto;
        else if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) escape = TemplateEscape.UrlPart;
        else return "url_prefix_required";
        return null;
    }

    /// <summary>A block's tags must all stand in element text, or all inside the same quoted attribute value.</summary>
    private static string? Block(TemplateHtmlPosition[] tags)
    {
        var first = tags[0];
        if (tags.All(x => x.Kind == TemplateHtmlPositionKind.Text)) return null;
        if (tags.All(x => x.Kind == TemplateHtmlPositionKind.AttributeValue && x.AttributeId == first.AttributeId))
            return Forbidden(first) ?? (UrlAttributes.Contains(first.Attribute) ? "block_in_url" : null);
        return first.Kind is TemplateHtmlPositionKind.Comment or TemplateHtmlPositionKind.RawText
            or TemplateHtmlPositionKind.Ambiguous && tags.All(x => x.Kind == first.Kind)
            ? Reason(first.Kind) : "block_crosses_position";
    }

    /// <summary>The HTML as it renders, comments of the template removed, with one marker per tag.</summary>
    private sealed class Marked
    {
        private readonly StringBuilder html = new();
        private readonly List<(int Start, int Length, TemplateMark Mark, bool Literal)> segments = [];

        public Marked(TemplateDocument document)
        {
            Write(document.Nodes);
            Html = html.ToString();
        }

        public string Html { get; }
        public List<TemplateMarker> Markers { get; } = [];
        public List<TemplateMark> Marks { get; } = [];
        /// <summary>For output markers, the output's number.</summary>
        public Dictionary<int, int> Slots { get; } = [];
        /// <summary>For opening markers, the markers of the whole block.</summary>
        public Dictionary<int, List<int>> Blocks { get; } = [];

        public TemplateMark Locate(int offset)
        {
            var segment = segments.Last(x => x.Start <= offset);
            if (!segment.Literal) return segment.Mark;
            var before = Html.AsSpan(segment.Start, offset - segment.Start);
            var lines = before.Count('\n');
            return lines == 0 ? new(segment.Mark.Line, segment.Mark.Column + before.Length)
                : new(segment.Mark.Line + lines, before.Length - before.LastIndexOf('\n'));
        }

        private int Add(TemplateMarkerKind kind, string tag, TemplateMark mark)
        {
            var marker = string.Create(CultureInfo.InvariantCulture, $"{MarkerStart}{Markers.Count}\u0001 q");
            Markers.Add(new(html.Length, marker.Length, kind, tag));
            Marks.Add(mark);
            segments.Add((html.Length, marker.Length, mark, false));
            html.Append(marker);
            return Markers.Count - 1;
        }

        private void Write(IReadOnlyList<TemplateNode> nodes)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case TemplateLiteral literal:
                        segments.Add((html.Length, literal.Text.Length, literal.Mark, true));
                        html.Append(literal.Text);
                        break;
                    case TemplateOutput output:
                        Slots[Add(TemplateMarkerKind.Output, "{{" + Name(output.Path) + "}}", output.Mark)] = output.Slot;
                        break;
                    case TemplateIf condition:
                        var open = Add(TemplateMarkerKind.BlockOpen, "{{#if " + Name(condition.Path) + "}}", condition.Mark);
                        var tags = Blocks[open] = [open];
                        Write(condition.Then);
                        if (condition.Else is { } otherwise)
                        {
                            tags.Add(Add(TemplateMarkerKind.BlockElse, "{{else}}", condition.ElseMark));
                            Write(otherwise);
                        }
                        tags.Add(Add(TemplateMarkerKind.BlockClose, "{{/if}}", condition.End));
                        break;
                    case TemplateEach each:
                        var start = Add(TemplateMarkerKind.BlockOpen, "{{#each " + Name(each.Path) + "}}", each.Mark);
                        var loop = Blocks[start] = [start];
                        Write(each.Body);
                        loop.Add(Add(TemplateMarkerKind.BlockClose, "{{/each}}", each.End));
                        break;
                }
            }
        }

        /// <summary>Writes a parsed path back so that it parses to itself.</summary>
        private static string Name(TemplatePath path)
        {
            var name = string.Join('.', path.Segments);
            if (path.IsSystem) return name;
            if (path.FromRoot) return "@root." + name;
            if (path.FromItem && (path.Segments.Count == 0 || path.Segments[0] == "this" || name == "else"))
                return path.Segments.Count == 0 ? "this" : "this." + name;
            return name;
        }
    }
}
