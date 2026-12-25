using System.Globalization;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Domains.Mail.Imap;

/// <summary>One piece of a command: a line without its CR LF and literal marker, or the octets of a literal.</summary>
public readonly record struct ImapPart(ReadOnlyMemory<byte> Data, bool Literal);

public readonly record struct ImapLiteralMarker(int Start, long Size, bool NonSynchronizing);

public enum ImapParseError { None, Syntax, UnknownCommand, BadCharset }

public sealed record ImapParse(string? Tag, ImapCommand? Command, ImapParseError Error);

/// <summary>The command grammar of RFC 3501 with the extensions this server offers. Everything is bounded and nothing
/// is kept that the caller did not hand in (009-FR-018).</summary>
public static class ImapCommandParser
{
    public const int MaximumTag = 64, MaximumFetchItems = 50, MaximumHeaderFields = 100, MaximumPartDepth = 20;
    public const int MaximumSearchDepth = 20, MaximumSearchKeys = 1000, MaximumFlags = 100, MaximumIdPairs = 30;
    private const int MaximumMechanism = 32;

    /// <summary>The "{n}" or "{n+}" (RFC 7888) that ends a line announcing a literal.</summary>
    public static ImapLiteralMarker? FindLiteral(ReadOnlySpan<byte> line)
    {
        if (line.Length < 3 || line[^1] != '}') return null;
        var open = line.LastIndexOf((byte)'{');
        if (open < 0) return null;
        var digits = line[(open + 1)..^1];
        var nonSynchronizing = digits.Length > 0 && digits[^1] == '+';
        if (nonSynchronizing) digits = digits[..^1];
        if (digits.IsEmpty) return null;
        long size = 0;
        foreach (var digit in digits)
        {
            if (digit is < (byte)'0' or > (byte)'9') return null;
            size = size > (long.MaxValue - 9) / 10 ? long.MaxValue : size * 10 + (digit - '0');
        }
        return new(open, size, nonSynchronizing);
    }

    public static ImapParse Parse(IReadOnlyList<ImapPart> parts)
    {
        var reader = new Reader(parts);
        var tag = reader.Tag();
        if (tag is null) return new(null, null, ImapParseError.Syntax);
        if (!reader.Space() || reader.Atom() is not { } name) return new(tag, null, ImapParseError.Syntax);
        try
        {
            var command = Command(reader, name.ToUpperInvariant(), out var error);
            if (error != ImapParseError.None) return new(tag, null, error);
            return command is not null && reader.AtEnd ? new(tag, command, ImapParseError.None)
                : new(tag, null, ImapParseError.Syntax);
        }
        catch (FormatException) { return new(tag, null, ImapParseError.Syntax); }
    }

    /// <summary>The APPEND whose message is the literal about to come, or null when that literal is something else.
    /// The last part ends where the literal marker was.</summary>
    public static ImapCommand? ParseAppend(IReadOnlyList<ImapPart> parts)
    {
        var reader = new Reader(parts);
        if (reader.Tag() is null || !reader.Space() || !"APPEND".Equals(reader.Atom(), StringComparison.OrdinalIgnoreCase) ||
            !reader.Space()) return null;
        try
        {
            var mailbox = MailboxName(reader);
            if (!reader.Space()) return null;
            var flags = MessageFlags.None;
            IReadOnlyList<string> keywords = [];
            DateTimeOffset? date = null;
            if (reader.Take('('))
            {
                (flags, keywords) = Flags(reader, parenthesized: true);
                if (!reader.Space()) return null;
            }
            if (reader.Peek == '"')
            {
                date = ImapDates.ParseDateTime(reader.String()) ?? throw new FormatException();
                if (!reader.Space()) return null;
            }
            return reader.AtEnd ? new(ImapVerb.Append) { Mailbox = mailbox, Append = new(flags, keywords, date) } : null;
        }
        catch (FormatException) { return null; }
    }

    private static ImapCommand? Command(Reader reader, string name, out ImapParseError error)
    {
        error = ImapParseError.None;
        var uid = false;
        if (name == "UID")
        {
            Required(reader.Space());
            name = reader.Atom()?.ToUpperInvariant() ?? throw new FormatException();
            uid = true;
            if (name is not ("COPY" or "MOVE" or "FETCH" or "STORE" or "SEARCH" or "EXPUNGE"))
            {
                error = ImapParseError.UnknownCommand;
                return null;
            }
        }
        switch (name)
        {
            case "CAPABILITY": return new(ImapVerb.Capability);
            case "NOOP": return new(ImapVerb.Noop);
            case "LOGOUT": return new(ImapVerb.Logout);
            case "CHECK": return new(ImapVerb.Check);
            case "CLOSE": return new(ImapVerb.Close);
            case "IDLE": return new(ImapVerb.Idle);
            case "NAMESPACE": return new(ImapVerb.Namespace);
            case "UNSELECT": return new(ImapVerb.Unselect);
            case "EXPUNGE":
                if (!uid) return new(ImapVerb.Expunge);
                Required(reader.Space());
                return new(ImapVerb.Expunge) { Uid = true, Set = Set(reader) };
            case "ID": return Id(reader);
            case "AUTHENTICATE": return Authenticate(reader);
            case "LOGIN":
            {
                Required(reader.Space());
                var user = reader.AString();
                Required(reader.Space());
                return new(ImapVerb.Login) { User = user, Secret = reader.AString() };
            }
            case "SELECT": return Named(reader, ImapVerb.Select);
            case "EXAMINE": return Named(reader, ImapVerb.Examine);
            case "CREATE": return Named(reader, ImapVerb.Create);
            case "DELETE": return Named(reader, ImapVerb.Delete);
            case "SUBSCRIBE": return Named(reader, ImapVerb.Subscribe);
            case "UNSUBSCRIBE": return Named(reader, ImapVerb.Unsubscribe);
            case "GETQUOTAROOT": return Named(reader, ImapVerb.GetQuotaRoot);
            case "GETQUOTA": return Named(reader, ImapVerb.GetQuota);
            case "SETQUOTA":
                // Nobody sets a quota here; the arguments do not matter.
                Required(reader.Space());
                reader.SkipRest();
                return new(ImapVerb.SetQuota);
            case "RENAME":
            {
                Required(reader.Space());
                var from = MailboxName(reader);
                Required(reader.Space());
                return new(ImapVerb.Rename) { Mailbox = from, Argument = MailboxName(reader) };
            }
            case "LIST" or "LSUB":
            {
                Required(reader.Space());
                var special = false;
                if (name == "LIST" && reader.Peek == '(')
                {
                    special = ListOptions(reader, "SPECIAL-USE") > 0;
                    Required(reader.Space());
                }
                var reference = MailboxName(reader);
                Required(reader.Space());
                var pattern = ImapUtf7.Decode(reader.ListPattern()) ?? throw new FormatException();
                if (name == "LIST" && reader.Space())
                {
                    Required(reader.TakeWord("RETURN") && reader.Space());
                    ListOptions(reader, "SPECIAL-USE", "CHILDREN");
                }
                return new(name == "LIST" ? ImapVerb.List : ImapVerb.Lsub)
                    { Mailbox = reference, Argument = pattern, SpecialUseOnly = special };
            }
            case "STATUS": return Status(reader);
            case "COPY" or "MOVE":
            {
                Required(reader.Space());
                var set = Set(reader);
                Required(reader.Space());
                return new(name == "COPY" ? ImapVerb.Copy : ImapVerb.Move) { Uid = uid, Set = set, Mailbox = MailboxName(reader) };
            }
            case "FETCH":
            {
                Required(reader.Space());
                var set = Set(reader);
                Required(reader.Space());
                return new(ImapVerb.Fetch) { Uid = uid, Set = set, Fetch = FetchItems(reader) };
            }
            case "STORE": return Store(reader, uid);
            case "SEARCH": return Search(reader, uid, out error);
            // APPEND is only complete together with its literal, which the session reads apart.
            case "APPEND": throw new FormatException();
            default:
                error = ImapParseError.UnknownCommand;
                return null;
        }
    }

    private static void Required(bool present)
    {
        if (!present) throw new FormatException();
    }

    private static ImapCommand Named(Reader reader, ImapVerb verb)
    {
        Required(reader.Space());
        return new(verb) { Mailbox = MailboxName(reader) };
    }

    private static string MailboxName(Reader reader) => ImapUtf7.Decode(reader.AString()) ?? throw new FormatException();

    private static UidSet Set(Reader reader) =>
        UidSet.Parse(reader.While(c => c is >= '0' and <= '9' or ':' or ',' or '*')) ?? throw new FormatException();

    private static ImapCommand Authenticate(Reader reader)
    {
        Required(reader.Space());
        var mechanism = reader.Atom() is { Length: <= MaximumMechanism } atom ? atom.ToUpperInvariant() : throw new FormatException();
        string? response = null;
        if (reader.Space())
        {
            response = reader.While(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=');
            Required(response.Length > 0);
        }
        return new(ImapVerb.Authenticate) { Argument = mechanism, InitialResponse = response };
    }

    // RFC 2971: what the client says about itself is checked and forgotten.
    private static ImapCommand Id(Reader reader)
    {
        Required(reader.Space());
        if (reader.Take('('))
        {
            var pairs = 0;
            while (!reader.Take(')'))
            {
                Required(pairs == 0 || reader.Space());
                reader.String();
                Required(reader.Space());
                if (!reader.Nil()) reader.String();
                Required(++pairs <= MaximumIdPairs);
            }
        }
        else Required(reader.Nil());
        return new(ImapVerb.Id);
    }

    private static ImapCommand Status(Reader reader)
    {
        Required(reader.Space());
        var mailbox = MailboxName(reader);
        Required(reader.Space() && reader.Take('('));
        var items = ImapStatusItems.None;
        do
        {
            items |= reader.Atom()?.ToUpperInvariant() switch
            {
                "MESSAGES" => ImapStatusItems.Messages,
                "RECENT" => ImapStatusItems.Recent,
                "UIDNEXT" => ImapStatusItems.UidNext,
                "UIDVALIDITY" => ImapStatusItems.UidValidity,
                "UNSEEN" => ImapStatusItems.Unseen,
                "DELETED" => ImapStatusItems.Deleted,
                "DELETED-STORAGE" => ImapStatusItems.DeletedStorage,
                "APPENDLIMIT" => ImapStatusItems.AppendLimit,
                _ => throw new FormatException()
            };
        }
        while (reader.Space());
        Required(reader.Take(')'));
        return new(ImapVerb.Status) { Mailbox = mailbox, Status = items };
    }

    private static IReadOnlyList<ImapFetchItem> FetchItems(Reader reader)
    {
        var list = reader.Take('(');
        var items = new List<ImapFetchItem>();
        do
        {
            var name = reader.While(c => char.IsAsciiLetterOrDigit(c) || c == '.').ToUpperInvariant();
            if (!list && name is "ALL" or "FAST" or "FULL")
            {
                items.AddRange([new(ImapFetchKind.Flags), new(ImapFetchKind.InternalDate), new(ImapFetchKind.Rfc822Size)]);
                if (name != "FAST") items.Add(new(ImapFetchKind.Envelope));
                if (name == "FULL") items.Add(new(ImapFetchKind.Body));
                return items;
            }
            items.Add(name switch
            {
                "ENVELOPE" => new(ImapFetchKind.Envelope),
                "FLAGS" => new(ImapFetchKind.Flags),
                "INTERNALDATE" => new(ImapFetchKind.InternalDate),
                "RFC822" => new(ImapFetchKind.Rfc822),
                "RFC822.HEADER" => new(ImapFetchKind.Rfc822Header),
                "RFC822.SIZE" => new(ImapFetchKind.Rfc822Size),
                "RFC822.TEXT" => new(ImapFetchKind.Rfc822Text),
                "UID" => new(ImapFetchKind.Uid),
                "BODYSTRUCTURE" => new(ImapFetchKind.BodyStructure),
                "BODY" => reader.Peek == '[' ? Section(reader, peek: false) : new(ImapFetchKind.Body),
                "BODY.PEEK" => Section(reader, peek: true),
                _ => throw new FormatException()
            });
            Required(items.Count <= MaximumFetchItems);
        }
        while (list && reader.Space());
        Required(!list || reader.Take(')'));
        return items;
    }

    private static ImapFetchItem Section(Reader reader, bool peek)
    {
        Required(reader.Take('['));
        var part = new List<int>();
        while (reader.Peek is >= '0' and <= '9')
        {
            var number = Number(reader.While(char.IsAsciiDigit));
            Required(number is >= 1 and <= int.MaxValue && part.Count < MaximumPartDepth);
            part.Add((int)number);
            if (!reader.Take('.')) break;
            Required(reader.Peek != ']');
        }
        var text = ImapSectionText.None;
        var fields = new List<string>();
        var name = reader.While(c => char.IsAsciiLetter(c) || c == '.').ToUpperInvariant();
        switch (name)
        {
            case "": break;
            case "HEADER": text = ImapSectionText.Header; break;
            case "TEXT": text = ImapSectionText.Text; break;
            case "MIME" when part.Count > 0: text = ImapSectionText.Mime; break;
            case "HEADER.FIELDS" or "HEADER.FIELDS.NOT":
                text = name.EndsWith("NOT", StringComparison.Ordinal) ? ImapSectionText.HeaderFieldsNot : ImapSectionText.HeaderFields;
                Required(reader.Space() && reader.Take('('));
                do
                {
                    var field = reader.AString();
                    Required(IsFieldName(field) && fields.Count < MaximumHeaderFields);
                    fields.Add(field);
                }
                while (reader.Space());
                Required(reader.Take(')'));
                break;
            default: throw new FormatException();
        }
        Required(reader.Take(']'));
        long? offset = null, count = null;
        if (reader.Take('<'))
        {
            offset = Number(reader.While(char.IsAsciiDigit));
            Required(reader.Take('.'));
            count = Number(reader.While(char.IsAsciiDigit));
            Required(count > 0 && reader.Take('>'));
        }
        return new(ImapFetchKind.Section) { Peek = peek, Part = part, Text = text, Fields = fields, Offset = offset, Count = count };
    }

    // A header name, limited to what can be repeated in a response as it is.
    private static bool IsFieldName(string name) =>
        name.Length is > 0 and <= 100 && name.All(c => IsAtomChar(c) && c != ':');

    private static ImapCommand Store(Reader reader, bool uid)
    {
        Required(reader.Space());
        var set = Set(reader);
        Required(reader.Space());
        var mode = reader.Take('+') ? ImapStoreMode.Add : reader.Take('-') ? ImapStoreMode.Remove : ImapStoreMode.Replace;
        var name = reader.Atom()?.ToUpperInvariant();
        Required(name is "FLAGS" or "FLAGS.SILENT" && reader.Space());
        var list = reader.Take('(');
        var (flags, keywords) = Flags(reader, list);
        return new(ImapVerb.Store) { Uid = uid, Set = set, Store = new(mode, name == "FLAGS.SILENT", flags, keywords) };
    }

    private static (MessageFlags, IReadOnlyList<string>) Flags(Reader reader, bool parenthesized)
    {
        var flags = MessageFlags.None;
        var keywords = new List<string>();
        var count = 0;
        if (parenthesized && reader.Take(')')) return (flags, keywords);
        do
        {
            if (reader.Take('\\'))
                flags |= reader.Atom()?.ToUpperInvariant() switch
                {
                    "SEEN" => MessageFlags.Seen,
                    "ANSWERED" => MessageFlags.Answered,
                    "FLAGGED" => MessageFlags.Flagged,
                    "DELETED" => MessageFlags.Deleted,
                    "DRAFT" => MessageFlags.Draft,
                    _ => throw new FormatException()
                };
            else keywords.Add(reader.Atom() ?? throw new FormatException());
            Required(++count <= MaximumFlags);
        }
        while (reader.Space());
        Required(!parenthesized || reader.Take(')'));
        return (flags, keywords);
    }

    private static ImapCommand? Search(Reader reader, bool uid, out ImapParseError error)
    {
        error = ImapParseError.None;
        Required(reader.Space());
        if (reader.TakeWord("CHARSET"))
        {
            Required(reader.Space());
            var charset = reader.AString().ToUpperInvariant();
            if (charset is not ("UTF-8" or "US-ASCII"))
            {
                error = ImapParseError.BadCharset;
                return null;
            }
            Required(reader.Space());
        }
        var total = 0;
        var keys = new List<ImapSearchKey>();
        do keys.Add(SearchKey(reader, 1, ref total));
        while (reader.Space());
        var search = keys.Count == 1 ? keys[0] : new ImapSearchKey(ImapSearchOp.And) { Keys = keys };
        return new(ImapVerb.Search) { Uid = uid, Search = search };
    }

    /// <returns>How many of the allowed options the parenthesized list holds.</returns>
    private static int ListOptions(Reader reader, params string[] allowed)
    {
        Required(reader.Take('('));
        var count = 0;
        if (reader.Take(')')) return count;
        do
        {
            var option = reader.Atom() ?? throw new FormatException();
            Required(++count <= allowed.Length && allowed.Contains(option, StringComparer.OrdinalIgnoreCase));
        }
        while (reader.Space());
        Required(reader.Take(')'));
        return count;
    }

    private static ImapSearchKey SearchKey(Reader reader, int depth, ref int total)
    {
        Required(depth <= MaximumSearchDepth && ++total <= MaximumSearchKeys);
        if (reader.Take('('))
        {
            var group = new List<ImapSearchKey>();
            do group.Add(SearchKey(reader, depth + 1, ref total));
            while (reader.Space());
            Required(reader.Take(')'));
            return new(ImapSearchOp.And) { Keys = group };
        }
        if (reader.Peek is >= '0' and <= '9' or '*') return new(ImapSearchOp.Sequence) { Set = Set(reader) };
        var name = reader.Atom()?.ToUpperInvariant() ?? throw new FormatException();
        switch (name)
        {
            case "ALL": return new(ImapSearchOp.All);
            case "ANSWERED": return new(ImapSearchOp.Answered);
            case "DELETED": return new(ImapSearchOp.Deleted);
            case "DRAFT": return new(ImapSearchOp.Draft);
            case "FLAGGED": return new(ImapSearchOp.Flagged);
            case "NEW": return new(ImapSearchOp.New);
            case "OLD": return new(ImapSearchOp.Old);
            case "RECENT": return new(ImapSearchOp.Recent);
            case "SEEN": return new(ImapSearchOp.Seen);
            case "UNANSWERED": return new(ImapSearchOp.Unanswered);
            case "UNDELETED": return new(ImapSearchOp.Undeleted);
            case "UNDRAFT": return new(ImapSearchOp.Undraft);
            case "UNFLAGGED": return new(ImapSearchOp.Unflagged);
            case "UNSEEN": return new(ImapSearchOp.Unseen);
        }
        Required(reader.Space());
        switch (name)
        {
            case "NOT": return new(ImapSearchOp.Not) { Keys = [SearchKey(reader, depth + 1, ref total)] };
            case "OR":
            {
                var first = SearchKey(reader, depth + 1, ref total);
                Required(reader.Space());
                return new(ImapSearchOp.Or) { Keys = [first, SearchKey(reader, depth + 1, ref total)] };
            }
            case "BCC": return new(ImapSearchOp.Bcc) { Value = reader.AString() };
            case "BODY": return new(ImapSearchOp.Body) { Value = reader.AString() };
            case "CC": return new(ImapSearchOp.Cc) { Value = reader.AString() };
            case "FROM": return new(ImapSearchOp.From) { Value = reader.AString() };
            case "SUBJECT": return new(ImapSearchOp.Subject) { Value = reader.AString() };
            case "TEXT": return new(ImapSearchOp.Text) { Value = reader.AString() };
            case "TO": return new(ImapSearchOp.To) { Value = reader.AString() };
            case "KEYWORD": return new(ImapSearchOp.Keyword) { Value = reader.Atom() ?? throw new FormatException() };
            case "UNKEYWORD": return new(ImapSearchOp.Unkeyword) { Value = reader.Atom() ?? throw new FormatException() };
            case "HEADER":
            {
                var field = reader.AString();
                Required(IsFieldName(field) && reader.Space());
                return new(ImapSearchOp.Header) { Field = field, Value = reader.AString() };
            }
            case "BEFORE": return Dated(reader, ImapSearchOp.Before);
            case "ON": return Dated(reader, ImapSearchOp.On);
            case "SINCE": return Dated(reader, ImapSearchOp.Since);
            case "SENTBEFORE": return Dated(reader, ImapSearchOp.SentBefore);
            case "SENTON": return Dated(reader, ImapSearchOp.SentOn);
            case "SENTSINCE": return Dated(reader, ImapSearchOp.SentSince);
            case "LARGER": return new(ImapSearchOp.Larger) { Number = Number(reader.While(char.IsAsciiDigit)) };
            case "SMALLER": return new(ImapSearchOp.Smaller) { Number = Number(reader.While(char.IsAsciiDigit)) };
            case "UID": return new(ImapSearchOp.Uid) { Set = Set(reader) };
            default: throw new FormatException();
        }
    }

    private static ImapSearchKey Dated(Reader reader, ImapSearchOp op)
    {
        var text = reader.Peek == '"' ? reader.String() : reader.Atom() ?? throw new FormatException();
        return new(op) { Date = ImapDates.ParseDate(text) ?? throw new FormatException() };
    }

    private static long Number(string digits) =>
        digits.Length is > 0 and <= 10 && long.Parse(digits, CultureInfo.InvariantCulture) is var value and <= uint.MaxValue
            ? value : throw new FormatException();

    private static bool IsAtomChar(char c) => c is > ' ' and < '\x7f' and not ('(' or ')' or '{' or '%' or '*' or '"' or '\\' or ']');

    /// <summary>A cursor over the parts. Only strings can be literals.</summary>
    private sealed class Reader(IReadOnlyList<ImapPart> parts)
    {
        private int part, position;

        private ReadOnlySpan<byte> Text => part < parts.Count && !parts[part].Literal ? parts[part].Data.Span : [];
        private bool LiteralNext => position >= Text.Length && part + 1 < parts.Count && parts[part + 1].Literal &&
            !parts[part].Literal;

        public int Peek => position < Text.Length ? Text[position] : -1;

        public bool AtEnd => part >= parts.Count - 1 && position >= Text.Length;

        public bool Take(char expected)
        {
            if (Peek != expected) return false;
            position++;
            return true;
        }

        public bool Space() => Take(' ');

        public void SkipRest() => (part, position) = (parts.Count, 0);

        public string While(Func<char, bool> accepted)
        {
            var start = position;
            var text = Text;
            while (position < text.Length && accepted((char)text[position])) position++;
            return System.Text.Encoding.Latin1.GetString(text[start..position]);
        }

        public string? Atom() => While(IsAtomChar) is { Length: > 0 } atom ? atom : null;

        public string? Tag()
        {
            var tag = While(c => (IsAtomChar(c) || c == ']') && c != '+');
            return tag.Length is > 0 and <= MaximumTag && (Peek is ' ' or -1) && !LiteralNext ? tag : null;
        }

        public bool TakeWord(string word)
        {
            var text = Text[position..];
            if (text.Length <= word.Length || text[word.Length] != ' ' ||
                !System.Text.Encoding.Latin1.GetString(text[..word.Length]).Equals(word, StringComparison.OrdinalIgnoreCase))
                return false;
            position += word.Length;
            return true;
        }

        public bool Nil()
        {
            var text = Text[position..];
            if (text.Length < 3 || !System.Text.Encoding.Latin1.GetString(text[..3]).Equals("NIL", StringComparison.OrdinalIgnoreCase))
                return false;
            position += 3;
            return true;
        }

        public string AString()
        {
            if (Peek == '"' || LiteralNext) return String();
            return While(c => IsAtomChar(c) || c == ']') is { Length: > 0 } atom ? atom : throw new FormatException();
        }

        public string ListPattern()
        {
            if (Peek == '"' || LiteralNext) return String();
            return While(c => IsAtomChar(c) || c is ']' or '%' or '*') is { Length: > 0 } atom ? atom : throw new FormatException();
        }

        /// <summary>A quoted string or a literal.</summary>
        public string String()
        {
            if (LiteralNext)
            {
                var literal = parts[part + 1].Data.Span;
                if (literal.Contains((byte)0)) throw new FormatException();
                part += 2;
                position = 0;
                return System.Text.Encoding.UTF8.GetString(literal);
            }
            if (!Take('"')) throw new FormatException();
            var text = Text;
            var value = new List<byte>();
            while (position < text.Length)
            {
                var current = text[position++];
                if (current == '"') return System.Text.Encoding.UTF8.GetString(value.ToArray());
                if (current == '\\')
                {
                    if (position >= text.Length || text[position] is not ((byte)'"' or (byte)'\\')) break;
                    current = text[position++];
                }
                else if (current is 0 or (byte)'\r' or (byte)'\n') break;
                value.Add(current);
            }
            throw new FormatException();
        }
    }
}
