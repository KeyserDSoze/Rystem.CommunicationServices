using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>FETCH. Content is streamed from the store a piece at a time; a length is announced only once the content
/// has been opened, and a failure after that closes the connection (009-FR-021).</summary>
internal sealed partial class ImapSession
{
    private const int FetchBatch = 100, ContentChunk = 64 * 1024;

    /// <summary>One piece of a message as the client named it: bytes already at hand, or a range of the content.</summary>
    private sealed record Segment(string Label, byte[]? Inline, long Start, long Length, bool Missing = false)
    {
        public override string ToString() => "Segment [redacted]";
    }

    private static bool IsSection(ImapFetchItem item) => item.Kind is ImapFetchKind.Section or ImapFetchKind.Rfc822
        or ImapFetchKind.Rfc822Header or ImapFetchKind.Rfc822Text;

    private static bool SetsSeen(ImapFetchItem item) => item.Kind is ImapFetchKind.Rfc822 or ImapFetchKind.Rfc822Text ||
        item.Kind == ImapFetchKind.Section && !item.Peek;

    private static (IReadOnlyList<int> Part, ImapSectionText Text) SectionOf(ImapFetchItem item) => item.Kind switch
    {
        ImapFetchKind.Rfc822Header => ([], ImapSectionText.Header),
        ImapFetchKind.Rfc822Text => ([], ImapSectionText.Text),
        ImapFetchKind.Rfc822 => ([], ImapSectionText.None),
        _ => (item.Part, item.Text)
    };

    // The stored header block stands for the header only when it holds all of it.
    private static bool Complete(byte[] header) => header.AsSpan().EndsWith("\r\n\r\n"u8) &&
        !header.AsSpan().StartsWith("\r\n"u8) && header.AsSpan().IndexOf("\n\n"u8) < 0;

    private async Task FetchAsync(string tag, ImapCommand command, IReadOnlyList<long> uids)
    {
        var current = selection!;
        var items = command.Fetch;
        var needsHeader = items.Any(x => x.Kind == ImapFetchKind.Envelope ||
            IsSection(x) && SectionOf(x) is { Part.Count: 0 } section && section.Text != ImapSectionText.None);
        var missing = false;
        foreach (var batch in uids.Chunk(FetchBatch))
        {
            var entries = await EntriesAsync(batch);
            var headers = needsHeader ? await Store.GetStructuresAsync(current.Context, current.Folder, batch, cancel) : null;
            foreach (var uid in batch)
            {
                cancel.ThrowIfCancellationRequested();
                if (!entries.TryGetValue(uid, out var entry) || needsHeader && !headers!.ContainsKey(uid))
                {
                    missing = true;
                    continue;
                }
                await FetchOneAsync(command, entry, needsHeader ? headers![uid].HeaderBlock : []);
            }
        }
        // By UID a message that is gone is simply not answered.
        await CompleteAsync(tag, (missing && !command.Uid ? "[EXPUNGEISSUED] " : "") + (command.Uid ? "UID " : "") + "FETCH completed",
            expunge: command.Uid);
    }

    private async Task FetchOneAsync(ImapCommand command, MailEntry entry, byte[] header)
    {
        var current = selection!;
        var items = command.Fetch;
        var sequence = current.View.SequenceOf(entry.Uid);
        var complete = Complete(header);
        MimePartLayout? layout = null;
        if (items.Any(x => x.Kind is ImapFetchKind.Body or ImapFetchKind.BodyStructure || IsSection(x) &&
                SectionOf(x) is var section && (section.Part.Count > 0 || !complete && section.Text != ImapSectionText.None)))
        {
            await using var content = await Store.OpenContentAsync(current.Context, current.Folder, entry.Uid, 0, cancel);
            layout = await MimeLayout.ReadAsync(content, cancel);
        }
        var segments = items.Select(x => IsSection(x) ? SegmentOf(x, entry, header, complete, layout) : null).ToArray();

        Stream? opened = null;
        try
        {
            var buffer = Array.Empty<byte>();
            var primed = 0;
            var first = segments.FirstOrDefault(x => x is { Inline: null, Length: > 0, Missing: false });
            if (first is not null)
            {
                buffer = new byte[ContentChunk];
                opened = await Store.OpenContentAsync(current.Context, current.Folder, entry.Uid, first.Start, cancel);
                primed = await opened.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, first.Length)), cancel);
                if (primed == 0) throw new MailStoreException(MailStoreFailure.ContentUnavailable);
            }
            var marked = false;
            if (!current.ReadOnly && !entry.Flags.HasFlag(MessageFlags.Seen) && items.Any(SetsSeen))
            {
                var updated = (await Store.SetFlagsAsync(current.Context, current.Folder, UidSet.Parse($"{entry.Uid}")!,
                    FlagChange.Add, MessageFlags.Seen, [], null, cancel)).Updated;
                if (updated.Count > 0) (entry, marked) = (updated[0], true);
            }

            response.Raw($"* {sequence} FETCH (");
            var written = 0;
            void Next(string name) => response.Raw((written++ > 0 ? " " : "") + name);
            void WriteFlags()
            {
                Next("");
                Flags(entry.Uid, entry.Flags, entry.Keywords);
                current.View.Record([entry.State]);
            }
            if (marked && items.All(x => x.Kind != ImapFetchKind.Flags)) WriteFlags();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                switch (item.Kind)
                {
                    case ImapFetchKind.Flags: WriteFlags(); break;
                    case ImapFetchKind.Uid: Next($"UID {entry.Uid}"); break;
                    case ImapFetchKind.Rfc822Size: Next($"RFC822.SIZE {entry.Size}"); break;
                    case ImapFetchKind.InternalDate: Next($"INTERNALDATE \"{ImapDates.Format(entry.InternalDate)}\""); break;
                    case ImapFetchKind.Envelope:
                        Next("ENVELOPE ");
                        ImapStructures.Envelope(response, header);
                        break;
                    case ImapFetchKind.Body or ImapFetchKind.BodyStructure:
                        Next(item.Kind == ImapFetchKind.Body ? "BODY " : "BODYSTRUCTURE ");
                        ImapStructures.Body(response, layout!, item.Kind == ImapFetchKind.BodyStructure);
                        break;
                    default:
                        var segment = segments[index]!;
                        Next(segment.Label + " ");
                        if (segment.Missing) response.Raw("NIL");
                        else if (segment.Length == 0) response.Raw("\"\"");
                        else if (segment.Inline is { } inline) response.Bytes(inline.AsSpan((int)segment.Start, (int)segment.Length));
                        else
                        {
                            // The piece that was primed belongs to the first content segment only.
                            var ready = ReferenceEquals(segment, first);
                            if (!ready)
                            {
                                if (opened is not null) await opened.DisposeAsync();
                                if (buffer.Length == 0) buffer = new byte[ContentChunk];
                                opened = await Store.OpenContentAsync(current.Context, current.Folder, entry.Uid, segment.Start, cancel);
                            }
                            streaming = true;
                            response.Raw($"{{{segment.Length}}}").End();
                            await SendAsync();
                            await CopyContentAsync(opened!, buffer, ready ? primed : 0, segment.Length);
                        }
                        break;
                }
                if (response.Length > ContentChunk)
                {
                    streaming = true;
                    await SendAsync();
                }
            }
            if (command.Uid && items.All(x => x.Kind != ImapFetchKind.Uid)) Next($"UID {entry.Uid}");
            response.Raw(")").End();
            await SendAsync();
            streaming = false;
        }
        finally
        {
            if (opened is not null) await opened.DisposeAsync();
        }
    }

    private async Task CopyContentAsync(Stream content, byte[] buffer, int ready, long length)
    {
        var count = ready;
        while (true)
        {
            // A literal carries any octet but NUL.
            cancel.ThrowIfCancellationRequested();
            buffer.AsSpan(0, count).Replace((byte)0, (byte)' ');
            await WriteAsync(buffer.AsMemory(0, count));
            length -= count;
            if (length == 0) return;
            count = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), cancel);
            if (count == 0) throw new IOException("The content is incomplete.");
        }
    }

    private static Segment SegmentOf(ImapFetchItem item, MailEntry entry, byte[] header, bool complete, MimePartLayout? layout)
    {
        var (path, text) = SectionOf(item);
        var label = item.Kind switch
        {
            ImapFetchKind.Rfc822 => "RFC822",
            ImapFetchKind.Rfc822Header => "RFC822.HEADER",
            ImapFetchKind.Rfc822Text => "RFC822.TEXT",
            _ => Label(item)
        };
        var segment = Whole(path, text, item.Fields, entry, header, complete, layout) is { } found
            ? found with { Label = label } : new Segment(label, null, 0, 0, Missing: true);
        if (item.Offset is not { } offset) return segment;
        var start = Math.Min(offset, segment.Length);
        return segment with
        {
            Label = $"{label}<{offset}>",
            Start = segment.Start + start,
            Length = Math.Min(item.Count!.Value, segment.Length - start)
        };
    }

    private static string Label(ImapFetchItem item)
    {
        var section = string.Join('.', item.Part);
        var text = item.Text switch
        {
            ImapSectionText.Header => "HEADER",
            ImapSectionText.HeaderFields => $"HEADER.FIELDS ({string.Join(' ', item.Fields)})",
            ImapSectionText.HeaderFieldsNot => $"HEADER.FIELDS.NOT ({string.Join(' ', item.Fields)})",
            ImapSectionText.Text => "TEXT",
            ImapSectionText.Mime => "MIME",
            _ => ""
        };
        return $"BODY[{section}{(section.Length > 0 && text.Length > 0 ? "." : "")}{text}]";
    }

    /// <returns>The range or bytes a section names, or null when the message has no such part.</returns>
    private static Segment? Whole(IReadOnlyList<int> path, ImapSectionText text, IReadOnlyList<string> fields, MailEntry entry,
        byte[] header, bool complete, MimePartLayout? layout)
    {
        static Segment Range(long start, long end) => new("", null, start, Math.Max(end - start, 0));
        static Segment Bytes(byte[] bytes) => new("", bytes, 0, bytes.Length);
        Segment Fields(byte[] from) =>
            Bytes(MimeLayout.FilterHeader(from, fields, exclude: text == ImapSectionText.HeaderFieldsNot));

        if (path.Count == 0)
            return text switch
            {
                ImapSectionText.None => Range(0, entry.Size),
                ImapSectionText.Header => complete ? Bytes(header) : Range(0, layout!.BodyStart),
                ImapSectionText.Text => Range(complete ? header.Length : layout!.BodyStart, entry.Size),
                _ => Fields(complete ? header : layout!.Header)
            };
        if (layout!.Find(path) is not { } part) return null;
        if (text == ImapSectionText.None) return Range(part.BodyStart, part.BodyEnd);
        if (text == ImapSectionText.Mime) return Range(part.HeaderStart, part.BodyStart);
        // The header and text of a section are those of an attached message.
        if (part.Message is not { } message) return null;
        return text switch
        {
            ImapSectionText.Header => Range(message.HeaderStart, message.BodyStart),
            ImapSectionText.Text => Range(message.BodyStart, message.BodyEnd),
            _ => Fields(message.Header)
        };
    }
}
