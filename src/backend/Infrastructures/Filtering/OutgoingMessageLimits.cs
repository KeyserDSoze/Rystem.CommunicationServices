using System.Runtime.InteropServices;
using MimeKit;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Filtering;

/// <summary>What of a message is worth asking rspamd about (015-AC-32, ADR 0280). rspamd leaves unread what is nested
/// deeper than 32 levels or comes after thousands of parts, and millions of links, also one link over and over, cost
/// it hundreds of megabytes. How many different links a message has is rspamd's to count: only it knows what it reads
/// as one.</summary>
public static class OutgoingMessageLimits
{
    public const int Parts = 500, Levels = 16, Links = 100_000;
    // The dot and the characters an address reads as one.
    private const string Dots = ".\u3002\uff0e\uff61";

    public static bool Allow(ReadOnlyMemory<byte> message)
    {
        if (!MemoryMarshal.TryGetArray(message, out var bytes)) bytes = message.ToArray();
        using var stream = new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false);
        // Before a parser builds it: millions of parts or header lines take it gigabytes.
        if (!MimeBounds.Fits(stream)) return false;
        stream.Position = 0;
        MimeMessage parsed;
        try { parsed = MimeMessage.Load(stream); }
        // What cannot be read cannot be counted.
        catch (FormatException) { return false; }
        using (parsed)
        {
            var pending = new Stack<(MimeEntity? Entity, int Level)>();
            pending.Push((parsed.Body, 0));
            int parts = 0, links = 0;
            while (pending.TryPop(out var next))
            {
                if (next.Entity is null) continue;
                if (++parts > Parts || next.Level > Levels) return false;
                switch (next.Entity)
                {
                    case Multipart multipart:
                        foreach (var child in multipart) pending.Push((child, next.Level + 1));
                        break;
                    case MessagePart forwarded:
                        pending.Push((forwarded.Message?.Body, next.Level + 1));
                        break;
                    case TextPart text:
                        if ((links += Count(text.Text, Links - links)) > Links) return false;
                        break;
                }
            }
            return true;
        }
    }

    // Occurrences of what reads as a link in text and in HTML source: a domain or an IP address, also within a web or
    // e-mail address, and whatever else follows "//". It stops one past the most.
    private static int Count(string text, int most)
    {
        var count = 0;
        var start = -1;
        for (var i = 0; i <= text.Length && count <= most; i++)
        {
            if (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '-' or '_' || Dots.Contains(text[i])))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                var name = text.AsSpan(start, i - start);
                if (IsDomain(name) || IsAddress(name) || start > 1 && text[start - 1] == '/' && text[start - 2] == '/')
                    count++;
                start = -1;
            }
        }
        return count;
    }

    private static bool IsAddress(ReadOnlySpan<char> name)
    {
        name = name.TrimEnd(Dots);
        int dots = 0, digits = 0;
        foreach (var c in name)
            if (char.IsAsciiDigit(c)) digits++;
            else if (Dots.Contains(c) && digits > 0) (dots, digits) = (dots + 1, 0);
            else return false;
        return dots == 3 && digits > 0;
    }

    private static bool IsDomain(ReadOnlySpan<char> name)
    {
        name = name.TrimEnd(Dots);
        var dot = name.LastIndexOfAny(Dots);
        if (dot < 1) return false;
        var top = name[(dot + 1)..];
        if (top.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)) return true;
        if (top.Length < 2) return false;
        foreach (var c in top) if (!char.IsLetter(c)) return false;
        return true;
    }
}
