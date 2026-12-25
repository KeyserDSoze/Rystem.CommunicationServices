namespace Rystem.CommunicationServices.Infrastructures.Templates;

internal enum HtmlPieceKind { Text, StartTag, EndTag, Comment, RawText }

internal sealed record HtmlAttribute(string Name, int Start, int End, bool Quoted);

/// <summary>A stretch of the source. For tags Name is the lower-case element name.</summary>
internal sealed record HtmlPiece(HtmlPieceKind Kind, int Start, int End, string Name = "",
    IReadOnlyList<HtmlAttribute>? Attributes = null);

/// <summary>Divides HTML as the tokenizer of the HTML standard does, without repairing or decoding anything.
/// MimeKit's tokenizer differs from browsers on some constructs, so positions are decided here. Unsupported is
/// where markup starts that clients may read in different ways.</summary>
internal sealed class HtmlScanner
{
    private static readonly HashSet<string> RawTextElements = new(StringComparer.Ordinal)
        { "script", "style", "textarea", "title", "xmp", "iframe", "noembed", "noframes", "noscript" };

    private readonly string html;
    private int position, text;

    private HtmlScanner(string html) => this.html = html;

    public List<HtmlPiece> Pieces { get; } = [];
    public int? Unsupported { get; private set; }

    public static HtmlScanner Scan(string html)
    {
        var scanner = new HtmlScanner(html);
        scanner.Run();
        return scanner;
    }

    private char At(int index) => index < html.Length ? html[index] : '\0';
    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';
    private void Refuse(int at) => Unsupported = Math.Min(Unsupported ?? at, at);

    private bool Follows(string value) =>
        position + value.Length <= html.Length &&
        html.AsSpan(position, value.Length).Equals(value, StringComparison.OrdinalIgnoreCase);

    private void Run()
    {
        while (position < html.Length)
        {
            if (html[position] != '<')
            {
                position++;
                continue;
            }
            var next = At(position + 1);
            if (char.IsAsciiLetter(next)) Tag(end: false);
            else if (next == '/' && char.IsAsciiLetter(At(position + 2))) Tag(end: true);
            else if (next == '!') Declaration();
            else if (next == '?' || next == '/' && position + 2 < html.Length) Bogus();
            else position++;
        }
        FlushText(html.Length);
    }

    private void FlushText(int end)
    {
        if (end > text) Pieces.Add(new(HtmlPieceKind.Text, text, end));
        text = end;
    }

    private void Skip(HtmlPieceKind kind, int start, int end)
    {
        FlushText(start);
        Pieces.Add(new(kind, start, end));
        position = text = end;
    }

    /// <summary>A bogus comment, or a DOCTYPE, ends at the first greater-than sign.</summary>
    private void Bogus()
    {
        var close = html.IndexOf('>', position + 2);
        Skip(HtmlPieceKind.Comment, position, close < 0 ? html.Length : close + 1);
    }

    private void Declaration()
    {
        var start = position;
        position += 2;
        if (!Follows("--"))
        {
            // CDATA is a section only inside foreign content.
            if (Follows("[CDATA[")) Refuse(start);
            position = start;
            Bogus();
            return;
        }
        position += 2;
        if (At(position) == '>')
        {
            Skip(HtmlPieceKind.Comment, start, position + 1);
            return;
        }
        if (At(position) == '-' && At(position + 1) == '>')
        {
            Skip(HtmlPieceKind.Comment, start, position + 2);
            return;
        }
        for (var i = position; i < html.Length; i++)
        {
            if (html[i] != '-' || At(i + 1) != '-') continue;
            var close = At(i + 2) == '>' ? i + 3 : At(i + 2) == '!' && At(i + 3) == '>' ? i + 4 : 0;
            if (close == 0) continue;
            Skip(HtmlPieceKind.Comment, start, close);
            return;
        }
        Skip(HtmlPieceKind.Comment, start, html.Length);
    }

    private void Tag(bool end)
    {
        var start = position;
        FlushText(start);
        position += end ? 2 : 1;
        var nameStart = position;
        while (position < html.Length && !IsSpace(html[position]) && html[position] is not ('/' or '>')) position++;
        var name = html[nameStart..position].ToLowerInvariant();
        var attributes = new List<HtmlAttribute>();
        var closed = false;
        while (position < html.Length)
        {
            var c = html[position];
            if (IsSpace(c) || c == '/')
            {
                position++;
                continue;
            }
            if (c == '>')
            {
                position++;
                closed = true;
                break;
            }
            Attribute(attributes);
        }
        // A browser never emits an unterminated tag; it is kept without attributes, so nothing is admitted in it.
        if (!closed)
        {
            Pieces.Add(new(HtmlPieceKind.StartTag, start, html.Length, "", []));
            position = text = html.Length;
            return;
        }
        text = position;
        Pieces.Add(new(end ? HtmlPieceKind.EndTag : HtmlPieceKind.StartTag, start, position, name, attributes));
        if (end) return;
        if (name is "svg" or "math" or "plaintext") Refuse(start);
        if (name == "plaintext") Skip(HtmlPieceKind.RawText, position, html.Length);
        else if (RawTextElements.Contains(name)) RawText(name);
    }

    private void Attribute(List<HtmlAttribute> attributes)
    {
        var nameStart = position++;
        while (position < html.Length && !IsSpace(html[position]) && html[position] is not ('/' or '>' or '=')) position++;
        var name = html[nameStart..position].ToLowerInvariant();
        var afterName = position;
        while (position < html.Length && IsSpace(html[position])) position++;
        if (At(position) != '=')
        {
            attributes.Add(new(name, afterName, afterName, false));
            return;
        }
        position++;
        while (position < html.Length && IsSpace(html[position])) position++;
        if (At(position) is '"' or '\'')
        {
            var quote = html[position++];
            var close = html.IndexOf(quote, position);
            var end = close < 0 ? html.Length : close;
            attributes.Add(new(name, position, end, true));
            position = close < 0 ? html.Length : close + 1;
            return;
        }
        var start = position;
        while (position < html.Length && !IsSpace(html[position]) && html[position] != '>') position++;
        attributes.Add(new(name, start, position, false));
    }

    /// <summary>Raw text ends at the first matching end tag. Some clients, and browsers inside select or foreign
    /// content, read it as markup, so it may hold nothing that would then start a tag or an open comment.</summary>
    private void RawText(string name)
    {
        var start = position;
        var end = start;
        while ((end = html.IndexOf("</", end, StringComparison.Ordinal)) >= 0)
        {
            var after = end + 2 + name.Length;
            if (after < html.Length && (IsSpace(html[after]) || html[after] is '/' or '>') &&
                html.AsSpan(end + 2, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase)) break;
            end += 2;
        }
        if (end < 0) end = html.Length;
        if (StartsMarkup(html.AsSpan(start, end - start))) Refuse(start);
        if (end > start) Skip(HtmlPieceKind.RawText, start, end);
    }

    private static bool StartsMarkup(ReadOnlySpan<char> content)
    {
        for (var i = content.IndexOf('<'); i >= 0;)
        {
            var rest = content[i..];
            var skip = 1;
            if (rest.StartsWith("<!--"))
            {
                // A complete comment with no other less-than sign reads the same either way.
                var close = rest[4..].IndexOf("-->");
                if (close < 0 || rest[4..(4 + close)].Contains('<')) return true;
                skip = 4 + close + 3;
            }
            else if (rest.Length > 1 && (char.IsAsciiLetter(rest[1]) || rest[1] is '/' or '!' or '?')) return true;
            var next = content[(i + skip)..].IndexOf('<');
            i = next < 0 ? -1 : i + skip + next;
        }
        return false;
    }
}
