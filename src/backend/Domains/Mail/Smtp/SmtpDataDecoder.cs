using System.Buffers;

namespace Rystem.CommunicationServices.Domains.Mail.Smtp;

public enum SmtpDataStatus { NeedMore, Complete, Violation }

/// <summary>Why a message is refused. A bare line break or NUL ends the connection; the others are answered
/// after the message.</summary>
public enum SmtpDataProblem { None, BareLineBreak, Nul, LineTooLong, TooLarge, HeaderTooLarge, TooManyHeaders }

/// <summary>The message data after DATA (RFC 5321 4.5.2). Only CR LF . CR LF ends it; a bare CR, bare LF or NUL is
/// never repaired, so no other server can be made to read a second message out of it (004-FR-007).</summary>
public sealed class SmtpDataDecoder(long maximumBytes)
{
    public const int MaximumLineOctets = 998;
    public const int MaximumHeaderBytes = 256 * 1024;
    public const int MaximumHeaderFields = 500;

    private enum State { LineStart, Dot, DotCr, Text, Cr, End }

    private State state = State.LineStart;
    private int line;
    private bool header = true;
    private long headerBytes;
    private int headerFields;

    public SmtpDataProblem Problem { get; private set; }
    /// <summary>Octets of message data read so far, kept or not.</summary>
    public long Length { get; private set; }

    /// <param name="consumed">Octets of the input that belong to the data, its end included.</param>
    public SmtpDataStatus Decode(ReadOnlySpan<byte> input, IBufferWriter<byte> output, out int consumed)
    {
        consumed = 0;
        if (state == State.End) return SmtpDataStatus.Complete;
        while (consumed < input.Length)
        {
            var b = input[consumed];
            if (b == 0) return Violation(SmtpDataProblem.Nul);
            switch (state)
            {
                case State.LineStart or State.Dot when b == '\n':
                    return Violation(SmtpDataProblem.BareLineBreak);
                case State.LineStart when b == '.':
                    state = State.Dot;
                    consumed++;
                    continue;
                case State.Dot when b == '\r':
                    state = State.DotCr;
                    consumed++;
                    continue;
                case State.DotCr:
                    if (b != '\n') return Violation(SmtpDataProblem.BareLineBreak);
                    consumed++;
                    state = State.End;
                    return SmtpDataStatus.Complete;
                case State.Cr:
                    if (b != '\n') return Violation(SmtpDataProblem.BareLineBreak);
                    consumed++;
                    EndLine(output);
                    continue;
                case State.LineStart or State.Dot or State.Text:
                    if (b == '\n') return Violation(SmtpDataProblem.BareLineBreak);
                    if (b == '\r')
                    {
                        state = State.Cr;
                        consumed++;
                        continue;
                    }
                    if (line == 0) StartLine(b);
                    state = State.Text;
                    var run = input[consumed..];
                    var stop = run.IndexOfAny((byte)'\r', (byte)'\n', (byte)0);
                    if (stop >= 0) run = run[..stop];
                    Keep(run, output);
                    consumed += run.Length;
                    continue;
            }
        }
        return SmtpDataStatus.NeedMore;
    }

    private void StartLine(byte first)
    {
        if (header && first is not ((byte)' ' or (byte)'\t') && ++headerFields > MaximumHeaderFields)
            Refuse(SmtpDataProblem.TooManyHeaders);
    }

    private void Keep(ReadOnlySpan<byte> text, IBufferWriter<byte> output)
    {
        line = (int)Math.Min(line + (long)text.Length, int.MaxValue);
        Count(text.Length);
        if (line > MaximumLineOctets) Refuse(SmtpDataProblem.LineTooLong);
        if (Problem == SmtpDataProblem.None) output.Write(text);
    }

    private void EndLine(IBufferWriter<byte> output)
    {
        Count(2);
        // The first empty line ends the header block.
        if (line == 0) header = false;
        if (Problem == SmtpDataProblem.None) output.Write("\r\n"u8);
        line = 0;
        state = State.LineStart;
    }

    private void Count(int octets)
    {
        Length += octets;
        if (Length > maximumBytes) Refuse(SmtpDataProblem.TooLarge);
        if (header && (headerBytes += octets) > MaximumHeaderBytes) Refuse(SmtpDataProblem.HeaderTooLarge);
    }

    // The first reason is the one answered.
    private void Refuse(SmtpDataProblem problem)
    {
        if (Problem == SmtpDataProblem.None) Problem = problem;
    }

    private SmtpDataStatus Violation(SmtpDataProblem problem)
    {
        Problem = problem;
        return SmtpDataStatus.Violation;
    }
}
