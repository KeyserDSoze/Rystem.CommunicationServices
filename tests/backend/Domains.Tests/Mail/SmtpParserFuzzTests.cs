using System.Buffers;
using System.Globalization;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Seeded random and mutated input: the failing case is reproduced by its seed.</summary>
public sealed class SmtpParserFuzzTests
{
    private static readonly byte[] Interesting = "\r\n.\0 <>@:=\"\\[]ab\u00ff"u8.ToArray();

    /// <summary>Vectors are kept escaped, so no tool can change their line endings.</summary>
    private static List<(string Name, byte[] Bytes)> Corpus()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Mail", "Corpus", "smtp", "vectors.tsv"));
        return lines.Where(x => x.Length > 0).Select(line =>
        {
            var parts = line.Split('\t', 2);
            var bytes = new List<byte>();
            var text = parts[1];
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '\\') { bytes.Add((byte)text[i]); continue; }
                switch (text[++i])
                {
                    case 'r': bytes.Add(13); break;
                    case 'n': bytes.Add(10); break;
                    case 'x': bytes.Add(byte.Parse(text.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 2; break;
                    default: bytes.Add((byte)text[i]); break;
                }
            }
            return (parts[0], bytes.ToArray());
        }).ToList();
    }

    private static byte[] Make(Random random, IReadOnlyList<(string, byte[] Bytes)> corpus, int iteration)
    {
        if (iteration % 3 == 0)
        {
            var noise = new byte[random.Next(0, 3000)];
            for (var i = 0; i < noise.Length; i++)
                noise[i] = random.Next(4) == 0 ? (byte)random.Next(256) : Interesting[random.Next(Interesting.Length)];
            return noise;
        }
        var data = corpus[random.Next(corpus.Count)].Bytes.ToList();
        for (var changes = random.Next(1, 8); changes > 0; changes--)
        {
            var at = random.Next(data.Count + 1);
            switch (random.Next(3))
            {
                case 0: data.Insert(at, Interesting[random.Next(Interesting.Length)]); break;
                case 1 when at < data.Count: data.RemoveAt(at); break;
                default: data.InsertRange(at, corpus[random.Next(corpus.Count)].Bytes); break;
            }
        }
        return data.ToArray();
    }

    /// <summary>Where a strict reader finds the first end of data: ".CRLF" at the start or after a CRLF.</summary>
    private static int FirstEnd(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(".\r\n"u8)) return 3;
        var at = data.IndexOf("\r\n.\r\n"u8);
        return at < 0 ? -1 : at + 5;
    }

    [Fact]
    public void Random_data_never_gives_a_second_terminator_or_a_bare_line_break()
    {
        var corpus = Corpus();
        Assert.NotEmpty(corpus);
        var random = new Random(20261225);
        var completed = 0;
        for (var iteration = 0; iteration < 6000; iteration++)
        {
            var data = Make(random, corpus, iteration);
            var decoder = new SmtpDataDecoder(2000);
            var output = new ArrayBufferWriter<byte>();
            var status = SmtpDataStatus.NeedMore;
            var consumed = 0;
            while (status == SmtpDataStatus.NeedMore && consumed < data.Length)
            {
                var take = Math.Min(data.Length - consumed, random.Next(1, 64));
                status = decoder.Decode(data.AsSpan(consumed, take), output, out var used);
                Assert.InRange(used, 0, take);
                if (status == SmtpDataStatus.NeedMore) Assert.Equal(take, used);
                consumed += used;
            }
            var written = output.WrittenSpan;
            Assert.True(written.Length <= 2000, $"iteration {iteration}: kept {written.Length}");
            Assert.True(written.IndexOf((byte)0) < 0, $"iteration {iteration}: NUL kept");
            for (var i = 0; i < written.Length; i++)
            {
                if (written[i] == 10) Assert.True(i > 0 && written[i - 1] == 13, $"iteration {iteration}: bare LF");
                if (written[i] == 13 && i + 1 < written.Length) Assert.True(written[i + 1] == 10, $"iteration {iteration}: bare CR");
            }
            if (status == SmtpDataStatus.Complete)
            {
                completed++;
                Assert.Equal(FirstEnd(data), consumed);
            }
            else if (status == SmtpDataStatus.NeedMore)
                Assert.Equal(-1, FirstEnd(data));
        }
        Assert.True(completed > 100, $"only {completed} completed");
    }

    [Fact]
    public void Random_command_lines_are_answered_without_failing()
    {
        var corpus = Corpus();
        var random = new Random(1225);
        var accepted = 0;
        for (var iteration = 0; iteration < 20000; iteration++)
        {
            var data = Make(random, corpus, iteration).AsSpan();
            while (true)
            {
                var status = SmtpCommandParser.FindLine(data, out var length);
                if (status != SmtpLineStatus.Complete) break;
                Assert.InRange(length, 0, SmtpCommandParser.MaximumLineOctets - 2);
                var parsed = SmtpCommandParser.Parse(data[..length]);
                Assert.True(parsed.Command is null != parsed.Error is null, $"iteration {iteration}");
                if (parsed.Command is { } command)
                {
                    accepted++;
                    if (command.Path is { IsNull: false } path)
                        Assert.All(path.Address, c => Assert.InRange(c, ' ', '~'));
                }
                else Assert.InRange(parsed.Error!.Code, 500, 599);
                data = data[(length + 2)..];
            }
        }
        Assert.True(accepted > 1000, $"only {accepted} accepted");
    }
}
