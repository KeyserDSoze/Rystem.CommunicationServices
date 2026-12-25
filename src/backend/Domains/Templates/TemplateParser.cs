using System.Text;

namespace Rystem.CommunicationServices.Domains.Templates;

/// <summary>A variable name: from the current item, or from the root with @root.</summary>
public sealed record TemplatePath(bool FromRoot, bool FromItem, IReadOnlyList<string> Segments)
{
    /// <summary>The one value the server supplies; variables cannot provide or replace it.</summary>
    public const string UnsubscribeUrl = "@unsubscribeUrl";
    public bool IsSystem { get; init; }
}
/// <summary>Where a tag starts, in lines and columns of the source, both from 1.</summary>
public readonly record struct TemplateMark(int Line, int Column);
public abstract record TemplateNode(TemplateMark Mark);
public sealed record TemplateLiteral(string Text, TemplateMark Mark) : TemplateNode(Mark);
public sealed record TemplateOutput(TemplatePath Path, int Slot, TemplateMark Mark) : TemplateNode(Mark);
public sealed record TemplateIf(TemplatePath Path, IReadOnlyList<TemplateNode> Then, IReadOnlyList<TemplateNode>? Else,
    TemplateMark ElseMark, TemplateMark End, TemplateMark Mark) : TemplateNode(Mark);
public sealed record TemplateEach(TemplatePath Path, IReadOnlyList<TemplateNode> Body, TemplateMark End, TemplateMark Mark)
    : TemplateNode(Mark);

public sealed record TemplateSyntaxError(string Reason, int Line, int Column);
/// <summary>Outputs are numbered from 0 in source order. Variables are the dotted names the template reads.</summary>
public sealed record TemplateDocument(IReadOnlyList<TemplateNode> Nodes, int Outputs, IReadOnlyList<string> Variables)
{
    public IReadOnlyList<string> Values { get; init; } = [];
    public IReadOnlyList<string> Lists { get; init; } = [];
}
public sealed record TemplateParseResult(TemplateDocument? Document, TemplateSyntaxError? Error);

/// <summary>The logic-less Mustache subset of specs/011-email-templates. It reads its input once and uses no
/// regular expressions.</summary>
public static class TemplateParser
{
    public static TemplateParseResult Parse(string source, int maximumBytes, bool singleLine = false)
    {
        if (source.Length > maximumBytes * 2L) return Failed("source_too_large", new(1, 1));
        if (FirstInvalid(source, singleLine) is { } invalid) return Failed("invalid_characters", invalid);
        if (Encoding.UTF8.GetByteCount(source) > maximumBytes) return Failed("source_too_large", new(1, 1));
        return new Reader(source.Replace("\r\n", "\n", StringComparison.Ordinal), singleLine).Read();
    }

    private static TemplateParseResult Failed(string reason, TemplateMark mark) => new(null, new(reason, mark.Line, mark.Column));

    private static TemplateMark? FirstInvalid(string source, bool singleLine)
    {
        var line = 1;
        var column = 1;
        for (var i = 0; i < source.Length; i++, column++)
        {
            var c = source[i];
            if (c == '\n' && !singleLine)
            {
                line++;
                column = 0;
                continue;
            }
            if (char.IsHighSurrogate(c) && i + 1 < source.Length && char.IsLowSurrogate(source[i + 1]))
            {
                i++;
                column++;
                continue;
            }
            var lineBreak = c == '\r' && !singleLine && i + 1 < source.Length && source[i + 1] == '\n';
            if (char.IsSurrogate(c) || singleLine && c is '\u2028' or '\u2029' ||
                char.IsControl(c) && !lineBreak && !(c == '\t' && !singleLine))
                return new(line, column);
        }
        return null;
    }

    private sealed class Reader(string source, bool subject)
    {
        private sealed class Block
        {
            public string Keyword = "";
            public TemplatePath? Path;
            public string Name = "";
            public TemplateMark Mark, ElseMark;
            public List<TemplateNode> Body = [];
            public List<TemplateNode>? Otherwise;
        }

        private readonly Stack<Block> open = new();
        private readonly List<TemplateNode> root = [];
        private readonly List<string> variables = [];
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        private readonly List<string> values = [], lists = [];
        private readonly StringBuilder literal = new();
        private TemplateMark literalMark;
        private int line = 1, lineStart, scanned, nodes, outputs;
        private TemplateSyntaxError? error;

        private List<TemplateNode> Target => open.Count == 0 ? root : open.Peek().Otherwise ?? open.Peek().Body;

        public TemplateParseResult Read()
        {
            var i = 0;
            while (i < source.Length && error is null)
            {
                if (source[i] == '\\' && Opens(i + 1))
                {
                    Flush();
                    literalMark = MarkAt(i + 1);
                    literal.Append("{{");
                    Flush();
                    i += 3;
                }
                else if (Opens(i))
                {
                    Flush();
                    i = Tag(i);
                }
                else
                {
                    if (literal.Length == 0) literalMark = MarkAt(i);
                    literal.Append(source[i++]);
                }
            }
            if (error is null) Flush();
            if (error is null && open.Count > 0) Fail("unclosed_block", open.Peek().Mark);
            return error is null
                ? new(new(root, outputs, variables) { Values = values, Lists = lists }, null) : new(null, error);
        }

        private bool Opens(int at) => at + 1 < source.Length && source[at] == '{' && source[at + 1] == '{';

        private TemplateMark MarkAt(int index)
        {
            for (; scanned < index; scanned++)
                if (source[scanned] == '\n')
                {
                    line++;
                    lineStart = scanned + 1;
                }
            return new(line, index - lineStart + 1);
        }

        private void Fail(string reason, TemplateMark mark) => error ??= new(reason, mark.Line, mark.Column);

        private void Add(TemplateNode node)
        {
            if (++nodes > TemplateLimits.MaximumNodes) Fail("too_many_nodes", node.Mark);
            else Target.Add(node);
        }

        private void Flush()
        {
            if (literal.Length == 0) return;
            Add(new TemplateLiteral(literal.ToString(), literalMark));
            literal.Clear();
        }

        /// <summary>Reads the tag at start and returns where the text continues.</summary>
        private int Tag(int start)
        {
            var mark = MarkAt(start);
            var close = source.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                Fail("unclosed_tag", mark);
                return source.Length;
            }
            var next = close + 2;
            var inner = source.AsSpan(start + 2, close - start - 2);
            if (inner.StartsWith("!")) return next;
            var text = inner.Trim(" \n\t").ToString();
            if (text.Length == 0) Fail("empty_name", mark);
            else if (text[0] == '#') Open(text[1..], mark);
            else if (text[0] == '/') Close(text[1..].Trim(), mark);
            else if (text == "else") Else(mark);
            else if ("{&>^=<*$".Contains(text[0])) Fail("unknown_tag", mark);
            else if (Path(text, mark) is { } path)
            {
                if (!path.IsSystem) Note(values, Remember(path));
                Add(new TemplateOutput(path, outputs++, mark));
            }
            return next;
        }

        private void Open(string tag, TemplateMark mark)
        {
            var space = tag.AsSpan().IndexOfAny(' ', '\n', '\t');
            var keyword = space < 0 ? tag : tag[..space];
            if (keyword is not ("if" or "each"))
            {
                Fail("unknown_tag", mark);
                return;
            }
            var argument = space < 0 ? "" : tag[space..].Trim();
            if (argument.Length == 0) Fail("empty_name", mark);
            else if (open.Count >= TemplateLimits.MaximumBlockDepth) Fail("block_too_deep", mark);
            else if (Path(argument, mark) is { } path)
            {
                if (path.IsSystem && keyword == "each")
                {
                    Fail("unknown_system_value", mark);
                    return;
                }
                var name = path.IsSystem ? "" : Remember(path);
                if (keyword == "each")
                {
                    Note(values, name);
                    Note(lists, name);
                }
                open.Push(new() { Keyword = keyword, Path = path, Name = name, Mark = mark });
            }
        }

        private void Else(TemplateMark mark)
        {
            if (open.Count == 0 || open.Peek().Keyword != "if" || open.Peek().Otherwise is not null)
            {
                Fail("unexpected_else", mark);
                return;
            }
            open.Peek().Otherwise = [];
            open.Peek().ElseMark = mark;
        }

        private void Close(string keyword, TemplateMark mark)
        {
            if (open.Count == 0) Fail("unexpected_end", mark);
            else if (open.Peek().Keyword != keyword) Fail("mismatched_end", mark);
            else
            {
                var block = open.Pop();
                Add(block.Keyword == "if"
                    ? new TemplateIf(block.Path!, block.Body, block.Otherwise, block.ElseMark, mark, block.Mark)
                    : new TemplateEach(block.Path!, block.Body, mark, block.Mark));
            }
        }

        private TemplatePath? Path(string text, TemplateMark mark)
        {
            var fromRoot = false;
            // A subject is a header and takes no link.
            if (text == TemplatePath.UnsubscribeUrl && !subject)
                return new(true, false, [TemplatePath.UnsubscribeUrl]) { IsSystem = true };
            if (text[0] == '@')
            {
                if (text.StartsWith("@root.", StringComparison.Ordinal)) fromRoot = true;
                else
                {
                    Fail(text == "@root" ? "invalid_name" : "unknown_system_value", mark);
                    return null;
                }
                text = text[6..];
            }
            var segments = text.Split('.').ToList();
            var insideEach = open.Any(x => x.Keyword == "each");
            var fromItem = insideEach && !fromRoot;
            if (!fromRoot && segments[0] == "this")
            {
                if (!insideEach)
                {
                    Fail("this_outside_each", mark);
                    return null;
                }
                segments.RemoveAt(0);
            }
            if (segments.Count > TemplateLimits.MaximumPathSegments || !segments.All(IsName))
            {
                Fail("invalid_name", mark);
                return null;
            }
            return new(fromRoot, fromItem, segments);
        }

        private static bool IsName(string value) => value.Length is >= 1 and <= 64 &&
            (char.IsAsciiLetter(value[0]) || value[0] == '_') && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        private static void Note(List<string> names, string name)
        {
            if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        }

        private string Remember(TemplatePath path)
        {
            var item = open.FirstOrDefault(x => x.Keyword == "each");
            var name = TemplateDocumentNames.Name(path, item?.Name);
            if (seen.Add(name)) variables.Add(name);
            return name;
        }
    }
}

internal static class TemplateDocumentNames
{
    /// <summary>The dotted name reported to callers; never a value. Items of a list are named after the list.</summary>
    public static string Name(TemplatePath path, string? item) =>
        string.Join('.', path.FromItem && item is not null ? path.Segments.Prepend(item) : path.Segments);
}
