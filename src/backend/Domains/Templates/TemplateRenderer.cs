using System.Globalization;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Templates;

/// <summary>How a value is written at one placeholder.</summary>
public enum TemplateEscape { Text, Subject, Html, UrlStart, UrlPart, UrlPartMailto }
public enum TemplateRenderStatus { Rendered, MissingVariable, InvalidVariable, TooLarge }
public sealed record TemplateRenderResult(TemplateRenderStatus Status, string? Output = null, string? Variable = null)
{
    public override string ToString() => "TemplateRenderResult " + Status;
}

/// <summary>Writes a parsed template with the caller's values. It evaluates nothing but presence and lists, and it
/// stops as soon as an iteration or size bound is passed.</summary>
public static class TemplateRenderer
{
    public static TemplateRenderResult Render(TemplateDocument document, IReadOnlyList<TemplateEscape> escapes,
        TemplateVariables variables, int maximumBytes, string? unsubscribeUrl = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(variables);
        if (escapes.Count != document.Outputs) throw new ArgumentException("One escape per output.", nameof(escapes));
        var writer = new Writer(escapes, variables.Root, maximumBytes,
            unsubscribeUrl is null ? null : TemplateValue.String(unsubscribeUrl));
        return writer.Write(document.Nodes, variables.Root, null)
            ? new(TemplateRenderStatus.Rendered, writer.Output.ToString())
            : new(writer.Status, Variable: writer.Variable);
    }

    /// <summary>Characters that reorder surrounding text.</summary>
    public static bool IsBidirectionalControl(char c) =>
        c is '\u061c' or '\u200e' or '\u200f' or (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069');

    private sealed class Writer(IReadOnlyList<TemplateEscape> escapes, TemplateValue root, int maximumBytes,
        TemplateValue? unsubscribe)
    {
        private int bytes, iterations;
        public StringBuilder Output { get; } = new();
        public TemplateRenderStatus Status { get; private set; }
        public string? Variable { get; private set; }

        public bool Write(IReadOnlyList<TemplateNode> nodes, TemplateValue item, string? itemName)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case TemplateLiteral literal:
                        if (!Append(literal.Text)) return false;
                        break;
                    case TemplateOutput output:
                        if (!Value(output, item, itemName)) return false;
                        break;
                    case TemplateIf condition:
                        var (tested, _) = Resolve(condition.Path, item);
                        if (!Write(IsTrue(tested) ? condition.Then : condition.Else ?? [], item, itemName)) return false;
                        break;
                    case TemplateEach each:
                        var (list, wrongPath) = Resolve(each.Path, item);
                        var name = TemplateDocumentNames.Name(each.Path, itemName);
                        if (!wrongPath && list is null or { Kind: TemplateValueKind.Null })
                            return Fail(TemplateRenderStatus.MissingVariable, name);
                        if (list is not { Kind: TemplateValueKind.List }) return Fail(TemplateRenderStatus.InvalidVariable, name);
                        foreach (var element in list.Items)
                        {
                            if (++iterations > TemplateLimits.MaximumIterations) return Fail(TemplateRenderStatus.TooLarge, null);
                            if (!Write(each.Body, element, name)) return false;
                        }
                        break;
                }
            }
            return true;
        }

        private bool Value(TemplateOutput output, TemplateValue item, string? itemName)
        {
            var (value, wrongPath) = Resolve(output.Path, item);
            var name = TemplateDocumentNames.Name(output.Path, itemName);
            if (!wrongPath && value is null or { Kind: TemplateValueKind.Null })
                return Fail(TemplateRenderStatus.MissingVariable, name);
            var text = value?.Kind switch
            {
                TemplateValueKind.String => value.AsString,
                TemplateValueKind.Integer => value.AsInteger.ToString(CultureInfo.InvariantCulture),
                _ => null
            };
            return text is not null && Escape(text, escapes[output.Slot]) is { } escaped
                ? Append(escaped) : Fail(TemplateRenderStatus.InvalidVariable, name);
        }

        /// <summary>A missing value is null; a path through something that is not an object is wrong.</summary>
        private (TemplateValue? Value, bool WrongPath) Resolve(TemplatePath path, TemplateValue item)
        {
            if (path.IsSystem) return (unsubscribe, false);
            var value = path.FromItem ? item : root;
            foreach (var segment in path.Segments)
            {
                if (value.Kind == TemplateValueKind.Null) return (null, false);
                if (value.Kind != TemplateValueKind.Object) return (null, true);
                if (value.Member(segment) is not { } member) return (null, false);
                value = member;
            }
            return (value, false);
        }

        private static bool IsTrue(TemplateValue? value) => value?.Kind switch
        {
            null or TemplateValueKind.Null => false,
            TemplateValueKind.Boolean => value.AsBoolean,
            TemplateValueKind.String => value.AsString.Length > 0,
            TemplateValueKind.List => value.Items.Count > 0,
            _ => true
        };

        private bool Append(string text)
        {
            bytes += Encoding.UTF8.GetByteCount(text);
            if (bytes > maximumBytes) return Fail(TemplateRenderStatus.TooLarge, null);
            Output.Append(text);
            return true;
        }

        private bool Fail(TemplateRenderStatus status, string? variable)
        {
            Status = status;
            Variable = variable;
            return false;
        }
    }

    /// <summary>Null when the value may not appear at this position. Nothing is ever stripped to make it fit.</summary>
    private static string? Escape(string value, TemplateEscape escape)
    {
        if (escape == TemplateEscape.Subject)
            return value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' || IsBidirectionalControl(c)) ? null : value;
        if (escape == TemplateEscape.UrlStart) return IsAbsoluteUrl(value) ? Html(value) : null;
        value = value.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (value.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))) return null;
        return escape switch
        {
            TemplateEscape.Text => value,
            TemplateEscape.Html => Html(value),
            TemplateEscape.UrlPart => Uri.EscapeDataString(value),
            TemplateEscape.UrlPartMailto => Uri.EscapeDataString(value).Replace("%40", "@", StringComparison.Ordinal),
            _ => null
        };
    }

    private static bool IsAbsoluteUrl(string value)
    {
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || IsBidirectionalControl(c))) return false;
        if (value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return value.Length > 7;
        return (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0;
    }

    private static string Html(string value) => new StringBuilder(value)
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;")
        .ToString();
}
