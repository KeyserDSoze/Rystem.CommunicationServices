using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Imap;

/// <summary>Where one MIME entity lies in the message and what its header says, as BODYSTRUCTURE needs it.</summary>
public sealed class MimePartLayout
{
    public string Type { get; internal set; } = "text";
    public string Subtype { get; internal set; } = "plain";
    public IReadOnlyList<(string Name, string Value)> Parameters { get; internal set; } = [];
    public string? Id { get; internal set; }
    public string? Description { get; internal set; }
    public string? Encoding { get; internal set; }
    public string? Md5 { get; internal set; }
    public string? Disposition { get; internal set; }
    public IReadOnlyList<(string Name, string Value)> DispositionParameters { get; internal set; } = [];
    public string? Language { get; internal set; }
    public string? Location { get; internal set; }
    /// <summary>The header as received, with its blank line; cut when it is larger than the bound.</summary>
    public byte[] Header { get; internal set; } = [];
    public long HeaderStart { get; internal set; }
    public long BodyStart { get; internal set; }
    public long BodyEnd { get; internal set; }
    public long Lines { get; internal set; }
    public List<MimePartLayout> Parts { get; } = [];
    public MimePartLayout? Message { get; internal set; }
    public bool IsMultipart => Type == "multipart";

    /// <summary>The part a section number names (RFC 3501 6.4.5), or null.</summary>
    public MimePartLayout? Find(IReadOnlyList<int> path)
    {
        var current = this;
        for (var i = 0; i < path.Count; i++)
        {
            var number = path[i];
            if (i > 0 && !current.IsMultipart)
            {
                if (current.Message is not { } message) return null;
                current = message;
            }
            if (current.IsMultipart)
            {
                if (number < 1 || number > current.Parts.Count) return null;
                current = current.Parts[number - 1];
            }
            else if (number != 1) return null;
        }
        return current;
    }
}

/// <summary>Reads a message once, line by line, and keeps only headers and offsets. Depth, parts and header sizes are
/// bounded; what goes beyond them stays part of its parent.</summary>
public static class MimeLayout
{
    private const int MaximumDepth = 20, MaximumEntities = 500, MaximumBoundary = 200, MaximumParameters = 100;
    private const int MaximumHeader = 64 * 1024, MaximumHeaders = 1024 * 1024, MaximumBodyLine = MaximumBoundary + 16;

    private sealed class Entity(MimePartLayout part)
    {
        public MimePartLayout Part { get; } = part;
        public MemoryStream? Header = new();
        public byte[]? Boundary;
        public bool Closed;
        public long FirstLine;
    }

    public static async Task<MimePartLayout> ReadAsync(Stream message, CancellationToken ct)
    {
        var scan = new Scan();
        var buffer = new byte[64 * 1024];
        var line = new byte[MaximumHeader];
        int kept = 0, read;
        long offset = 0, start = 0;
        var carriage = false;
        while ((read = await message.ReadAsync(buffer, ct)) > 0)
        {
            var position = 0;
            while (position < read)
            {
                var end = Array.IndexOf(buffer, (byte)'\n', position, read - position);
                var length = (end < 0 ? read : end + 1) - position;
                var copy = Math.Min(length, Math.Min(line.Length, scan.LineLimit) - kept);
                if (copy > 0)
                {
                    Array.Copy(buffer, position, line, kept, copy);
                    kept += copy;
                }
                offset += length;
                if (end < 0)
                {
                    carriage = buffer[read - 1] == '\r';
                    break;
                }
                var crlf = end > position ? buffer[end - 1] == '\r' : carriage;
                scan.Line(line.AsSpan(0, kept), start, offset, crlf ? 2 : 1);
                (kept, start, position, carriage) = (0, offset, end + 1, false);
            }
        }
        if (offset > start) scan.Line(line.AsSpan(0, kept), start, offset, 0);
        return scan.Finish(offset);
    }

    private sealed class Scan
    {
        private readonly List<Entity> open = [];
        private readonly MimePartLayout root = new();
        private int entities = 1, headers;
        private long lines;
        // Octets of the line terminator before the current line: they belong to a delimiter that follows.
        private int previous;

        public Scan() => open.Add(new(root));

        public int LineLimit => open[^1].Header is not null ? MaximumHeader : MaximumBodyLine;

        public void Line(ReadOnlySpan<byte> kept, long start, long next, int terminator)
        {
            var content = kept;
            if (content.Length > 0 && content[^1] == '\n') content = content[..^1];
            if (content.Length > 0 && content[^1] == '\r') content = content[..^1];
            if (!Delimiter(content, start, next))
            {
                var entity = open[^1];
                if (entity.Header is { } header)
                {
                    var room = Math.Min(MaximumHeader - (int)header.Length, MaximumHeaders - headers);
                    var take = Math.Min(kept.Length, Math.Max(room, 0));
                    header.Write(kept[..take]);
                    headers += take;
                    if (content.IsEmpty) EndHeader(entity, next, lines + 1);
                }
            }
            lines++;
            previous = terminator;
        }

        private bool Delimiter(ReadOnlySpan<byte> line, long start, long next)
        {
            if (!line.StartsWith("--"u8)) return false;
            for (var level = open.Count - 1; level >= 0; level--)
            {
                var entity = open[level];
                if (entity.Boundary is not { } boundary || entity.Closed || !line[2..].StartsWith(boundary)) continue;
                var rest = line[(2 + boundary.Length)..];
                var closing = rest.StartsWith("--"u8);
                if (closing) rest = rest[2..];
                if (rest.ContainsAnyExcept((byte)' ', (byte)'\t')) continue;
                Close(level + 1, start - previous, lines);
                if (closing) entity.Closed = true;
                else if (entities < MaximumEntities)
                {
                    var child = new MimePartLayout { HeaderStart = next };
                    if (entity.Part.Subtype == "digest") (child.Type, child.Subtype) = ("message", "rfc822");
                    entity.Part.Parts.Add(child);
                    open.Add(new(child));
                    entities++;
                }
                return true;
            }
            return false;
        }

        // Ends every entity above a level; a header still open ends where the entity does.
        private void Close(int level, long end, long endLine)
        {
            for (var i = open.Count - 1; i >= level; i--)
            {
                var entity = open[i];
                if (entity.Header is not null)
                {
                    var at = Math.Max(end, entity.Part.HeaderStart);
                    Describe(entity, at);
                    entity.Part.BodyStart = at;
                    entity.FirstLine = endLine;
                    // A declared message with no content at all still has an (empty) one.
                    if (entity.Part is { Type: "message", Subtype: "rfc822" })
                        entity.Part.Message = new() { HeaderStart = at, BodyStart = at, BodyEnd = at };
                }
                var part = entity.Part;
                part.BodyEnd = Math.Max(end, part.BodyStart);
                part.Lines = part.BodyEnd > part.BodyStart ? Math.Max(endLine - entity.FirstLine, 1) : 0;
                open.RemoveAt(i);
            }
        }

        private void EndHeader(Entity entity, long bodyStart, long firstLine)
        {
            var part = entity.Part;
            var boundary = Describe(entity, bodyStart);
            part.BodyStart = bodyStart;
            entity.FirstLine = firstLine;
            var nest = open.Count < MaximumDepth && entities < MaximumEntities;
            if (part.IsMultipart)
            {
                if (nest && boundary is { Length: > 0 and <= MaximumBoundary })
                    entity.Boundary = System.Text.Encoding.UTF8.GetBytes(boundary);
            }
            else if (part is { Type: "message", Subtype: "rfc822" })
            {
                var encoded = part.Encoding is "base64" or "quoted-printable";
                if (!nest || encoded) (part.Type, part.Subtype) = ("application", "octet-stream");
                else
                {
                    part.Message = new() { HeaderStart = bodyStart };
                    open.Add(new(part.Message));
                    entities++;
                }
            }
        }

        public MimePartLayout Finish(long length)
        {
            Close(0, length, lines);
            return root;
        }

        /// <returns>The boundary of a multipart.</returns>
        private static string? Describe(Entity entity, long bodyStart)
        {
            var part = entity.Part;
            part.Header = entity.Header!.ToArray();
            entity.Header = null;
            string? boundary = null;
            foreach (var (name, value) in Fields(part.Header))
            {
                switch (name.ToLowerInvariant())
                {
                    case "content-type":
                        var (type, parameters) = Structured(value);
                        var slash = type.IndexOf('/');
                        if (slash <= 0 || slash == type.Length - 1) break;
                        (part.Type, part.Subtype) = (type[..slash].ToLowerInvariant(), type[(slash + 1)..].ToLowerInvariant());
                        part.Parameters = parameters;
                        boundary = parameters.FirstOrDefault(x => x.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase)).Value;
                        break;
                    case "content-disposition":
                        var (disposition, given) = Structured(value);
                        if (disposition.Length == 0) break;
                        (part.Disposition, part.DispositionParameters) = (disposition.ToLowerInvariant(), given);
                        break;
                    case "content-transfer-encoding": part.Encoding = value.Trim().ToLowerInvariant(); break;
                    case "content-id": part.Id = value.Trim(); break;
                    case "content-description": part.Description = value.Trim(); break;
                    case "content-md5": part.Md5 = value.Trim(); break;
                    case "content-language": part.Language = value.Trim(); break;
                    case "content-location": part.Location = value.Trim(); break;
                }
            }
            return boundary;
        }
    }

    /// <summary>The header fields in order, unfolded, their values decoded as UTF-8.</summary>
    public static IReadOnlyList<(string Name, string Value)> Fields(ReadOnlySpan<byte> header)
    {
        var result = new List<(string, string)>();
        foreach (var (start, length) in Ranges(header))
        {
            var field = header.Slice(start, length);
            var colon = field.IndexOf((byte)':');
            if (colon <= 0) continue;
            var value = System.Text.Encoding.UTF8.GetString(field[(colon + 1)..])
                .Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            result.Add((System.Text.Encoding.Latin1.GetString(field[..colon]).TrimEnd(), value.Trim(' ', '\t')));
        }
        return result;
    }

    /// <summary>The fields named, or all others, as received and followed by a blank line.</summary>
    public static byte[] FilterHeader(ReadOnlySpan<byte> header, IReadOnlyList<string> names, bool exclude)
    {
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var result = new MemoryStream();
        foreach (var (start, length) in Ranges(header))
        {
            var field = header.Slice(start, length);
            var colon = field.IndexOf((byte)':');
            if (colon <= 0 || wanted.Contains(System.Text.Encoding.Latin1.GetString(field[..colon]).TrimEnd()) == exclude) continue;
            result.Write(field);
            if (field[^1] != '\n') result.Write("\r\n"u8);
        }
        result.Write("\r\n"u8);
        return result.ToArray();
    }

    // Each field with its continuation lines and terminators, up to the blank line.
    private static List<(int Start, int Length)> Ranges(ReadOnlySpan<byte> header)
    {
        var result = new List<(int, int)>();
        var start = -1;
        var position = 0;
        while (position < header.Length)
        {
            var end = header[position..].IndexOf((byte)'\n');
            var length = end < 0 ? header.Length - position : end + 1;
            var line = header.Slice(position, length);
            var blank = line is [(byte)'\n'] or [(byte)'\r', (byte)'\n'];
            if (blank) break;
            if (line[0] is not ((byte)' ' or (byte)'\t'))
            {
                if (start >= 0) result.Add((start, position - start));
                start = position;
            }
            position += length;
        }
        if (start >= 0) result.Add((start, position - start));
        return result;
    }

    // "type/subtype; name=value; name="quoted"" with comments (RFC 2045). Extended parameters stay as they are.
    private static (string Value, IReadOnlyList<(string Name, string Value)> Parameters) Structured(string text)
    {
        var position = 0;
        var parameters = new List<(string Name, string Value)>();
        void Skip()
        {
            var comments = 0;
            while (position < text.Length)
            {
                var c = text[position];
                if (c == '(') comments++;
                else if (c == ')' && comments > 0) comments--;
                else if (c == '\\' && comments > 0) position++;
                else if (comments == 0 && c is not (' ' or '\t')) return;
                position++;
            }
        }
        string Token(string stop)
        {
            var start = position;
            while (position < text.Length && stop.IndexOf(text[position]) < 0 && !char.IsControl(text[position])) position++;
            return text[start..position];
        }
        Skip();
        var value = Token("; \t(");
        while (parameters.Count < MaximumParameters)
        {
            Skip();
            var semicolon = position < text.Length ? text.IndexOf(';', position) : -1;
            if (semicolon < 0) break;
            position = semicolon + 1;
            Skip();
            var name = Token("=; \t(");
            Skip();
            if (name.Length == 0 || position >= text.Length || text[position] != '=') continue;
            position++;
            Skip();
            if (position < text.Length && text[position] == '"')
            {
                var quoted = new StringBuilder();
                position++;
                while (position < text.Length && text[position] != '"')
                {
                    if (text[position] == '\\' && position + 1 < text.Length) position++;
                    quoted.Append(text[position++]);
                }
                position++;
                parameters.Add((name.ToLowerInvariant(), quoted.ToString()));
            }
            else parameters.Add((name.ToLowerInvariant(), Token("; \t(")));
        }
        return (value, parameters);
    }
}
