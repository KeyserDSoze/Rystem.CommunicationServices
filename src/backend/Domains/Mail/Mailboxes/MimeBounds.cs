using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Mailboxes;

/// <summary>A cheap, bounded look at a message before a general MIME parser gets it: crafted headers and parts can
/// cost a parser gigabytes and minutes. A message that does not fit is kept whole and treated as opaque. It errs on
/// the side of refusing: parameter forms it cannot follow do not fit.</summary>
public static class MimeBounds
{
    private const int MaximumBoundaries = 100, MaximumParts = 2000, MaximumBlockLines = 1000, MaximumHeaderLines = 20_000;
    private const int MaximumBlockBytes = 256 * 1024, MaximumHeaderBytes = 2 * 1024 * 1024, MaximumFieldBytes = 16 * 1024;

    public static bool Fits(Stream message)
    {
        var scan = new Scan();
        var buffer = new byte[64 * 1024];
        var line = new byte[MaximumFieldBytes + 1];
        int kept = 0;
        long length = 0;
        int read;
        while ((read = message.Read(buffer, 0, buffer.Length)) > 0)
        {
            var rest = buffer.AsSpan(0, read);
            while (!rest.IsEmpty)
            {
                var end = rest.IndexOf((byte)'\n');
                var part = end < 0 ? rest : rest[..end];
                var copy = Math.Min(part.Length, line.Length - kept);
                part[..copy].CopyTo(line.AsSpan(kept));
                kept += copy;
                length += part.Length;
                if (end < 0) break;
                if (kept > 0 && line[kept - 1] == '\r') { kept--; length--; }
                if (!scan.Line(line.AsSpan(0, kept), length)) return false;
                kept = 0;
                length = 0;
                rest = rest[(end + 1)..];
            }
        }
        return length == 0 || scan.Line(line.AsSpan(0, kept), length);
    }

    private sealed class Scan
    {
        private readonly List<byte[]> boundaries = [];
        private readonly StringBuilder field = new();
        private bool header = true, nested, digest;
        private int parts, blockLines, lines;
        private long blockBytes, bytes, fieldBytes;

        public bool Line(ReadOnlySpan<byte> line, long length)
        {
            if (line.StartsWith("--"u8) && Boundary(line[2..]) is { } closing)
            {
                if (!Finish()) return false;
                header = !closing;
                nested = digest;
                blockLines = 0;
                blockBytes = 0;
                return closing || ++parts <= MaximumParts;
            }
            if (!header) return true;
            if (length == 0)
            {
                if (!Finish()) return false;
                // An attached message begins with a header of its own.
                header = nested;
                nested = false;
                blockLines = 0;
                blockBytes = 0;
                return true;
            }
            blockBytes += length + 2;
            bytes += length + 2;
            if (++blockLines > MaximumBlockLines || ++lines > MaximumHeaderLines || blockBytes > MaximumBlockBytes ||
                bytes > MaximumHeaderBytes) return false;
            if (line.Length > 0 && line[0] is not ((byte)' ' or (byte)'\t') && !Finish()) return false;
            fieldBytes += length;
            if (field.Length <= MaximumFieldBytes) field.Append(Encoding.Latin1.GetString(line));
            return true;
        }

        private bool? Boundary(ReadOnlySpan<byte> rest)
        {
            foreach (var boundary in boundaries)
                if (rest.StartsWith(boundary)) return rest[boundary.Length..].StartsWith("--"u8);
            return null;
        }

        private bool Finish()
        {
            var text = field.ToString();
            var size = fieldBytes;
            field.Clear();
            fieldBytes = 0;
            if (!text.StartsWith("content-type", StringComparison.OrdinalIgnoreCase)) return true;
            if (size > MaximumFieldBytes) return false;
            nested |= text.Contains("message/", StringComparison.OrdinalIgnoreCase);
            digest |= text.Contains("multipart/digest", StringComparison.OrdinalIgnoreCase);
            var at = text.IndexOf("boundary", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return true;
            // Continued or escaped parameters would hide the parts from this scan.
            if (text.Contains('\\') || text.Contains("boundary*", StringComparison.OrdinalIgnoreCase)) return false;
            while (at >= 0)
            {
                var value = text.AsSpan(at + "boundary".Length).TrimStart();
                if (value.Length > 0 && value[0] == '=')
                {
                    value = value[1..].TrimStart();
                    var quoted = value.Length > 0 && value[0] == '"';
                    if (quoted) value = value[1..];
                    var end = quoted ? value.IndexOf('"') : value.IndexOfAny("; \t");
                    if (end >= 0) value = value[..end];
                    if (value.Length > 0)
                    {
                        if (boundaries.Count >= MaximumBoundaries) return false;
                        boundaries.Add(Encoding.Latin1.GetBytes(value.ToString()));
                    }
                }
                at = text.IndexOf("boundary", at + 8, StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }
    }
}
