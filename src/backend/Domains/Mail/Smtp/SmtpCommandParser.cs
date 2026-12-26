using System.Globalization;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Smtp;

/// <summary>A command or the reply that refuses the line.</summary>
public sealed record SmtpParse(SmtpCommand? Command, SmtpReply? Error);

public enum SmtpLineStatus { Incomplete, Complete, BareLineBreak, Nul, TooLong }

/// <summary>The command grammar of RFC 5321 without its lenient readings (004-FR-002, 004-FR-004).</summary>
public static class SmtpCommandParser
{
    /// <summary>Octets of one command line, CRLF included (004-FR-008).</summary>
    public const int MaximumLineOctets = 1024;

    /// <summary>Octets of a line that signs in with a token, CRLF included.</summary>
    public const int MaximumSignInLineOctets = 8192;

    public static bool IsSignIn(ReadOnlySpan<byte> line) =>
        line.Length >= 5 && System.Text.Ascii.EqualsIgnoreCase(line[..5], "AUTH "u8);

    /// <summary>Finds the end of the next command line. Only CR LF ends a line.</summary>
    /// <param name="length">Octets of the line without its CR LF.</param>
    public static SmtpLineStatus FindLine(ReadOnlySpan<byte> buffer, out int length, int maximum = MaximumLineOctets)
    {
        length = 0;
        var line = buffer[..Math.Min(buffer.Length, maximum)];
        var at = line.IndexOfAny((byte)'\r', (byte)'\n', (byte)0);
        if (at < 0) return buffer.Length >= maximum ? SmtpLineStatus.TooLong : SmtpLineStatus.Incomplete;
        if (line[at] == 0) return SmtpLineStatus.Nul;
        if (line[at] == '\n') return SmtpLineStatus.BareLineBreak;
        if (at + 1 == buffer.Length)
            return at + 1 >= maximum ? SmtpLineStatus.TooLong : SmtpLineStatus.Incomplete;
        if (buffer[at + 1] != '\n') return SmtpLineStatus.BareLineBreak;
        if (at > maximum - 2) return SmtpLineStatus.TooLong;
        length = at;
        return SmtpLineStatus.Complete;
    }

    /// <param name="line">One line without its CR LF.</param>
    /// <param name="submission">Keeps what AUTH carries and accepts the AUTH parameter of MAIL (RFC 4954), which
    /// is not used. A listener without sign-in reads neither.</param>
    public static SmtpParse Parse(ReadOnlySpan<byte> line, bool submission = false)
    {
        var maximum = submission && IsSignIn(line) ? MaximumSignInLineOctets : MaximumLineOctets;
        if (line.Length > maximum - 2) return Refuse(500, "5.5.6", "Line too long");
        var ascii = true;
        foreach (var b in line)
        {
            if (b is < 32 or 127) return Refuse(500, "5.5.2", "Syntax error");
            ascii &= b < 128;
        }
        var text = Encoding.Latin1.GetString(line);
        var space = text.IndexOf(' ');
        var name = (space < 0 ? text : text[..space]).ToUpperInvariant();
        var rest = space < 0 ? "" : text[(space + 1)..];
        SmtpVerb? verb = name switch
        {
            "HELO" => SmtpVerb.Helo, "EHLO" => SmtpVerb.Ehlo, "MAIL" => SmtpVerb.Mail, "RCPT" => SmtpVerb.Rcpt,
            "DATA" => SmtpVerb.Data, "RSET" => SmtpVerb.Rset, "NOOP" => SmtpVerb.Noop, "QUIT" => SmtpVerb.Quit,
            "VRFY" => SmtpVerb.Vrfy, "HELP" => SmtpVerb.Help, "STARTTLS" => SmtpVerb.StartTls,
            "EXPN" => SmtpVerb.Expn, "AUTH" => SmtpVerb.Auth, "BDAT" => SmtpVerb.Bdat, _ => null
        };
        if (verb is not { } known) return Refuse(500, "5.5.1", "Command not recognized");
        if (!ascii)
            return known is SmtpVerb.Mail or SmtpVerb.Rcpt
                ? Refuse(553, "5.6.7", "Only ASCII addresses are accepted")
                : Refuse(500, "5.5.2", "Syntax error");
        switch (known)
        {
            case SmtpVerb.Helo or SmtpVerb.Ehlo:
                var client = rest.TrimEnd(' ');
                return IsClientName(client) ? Accept(new(known, client)) : Syntax();
            case SmtpVerb.Data or SmtpVerb.Rset or SmtpVerb.Quit or SmtpVerb.StartTls:
                return rest.AsSpan().TrimEnd(' ').IsEmpty ? Accept(new(known)) : Syntax();
            case SmtpVerb.Mail:
                return Envelope(known, rest, "FROM:", submission);
            case SmtpVerb.Rcpt:
                return Envelope(known, rest, "TO:", submission);
            case SmtpVerb.Auth when submission:
                return Accept(new(known, rest.TrimEnd(' ')));
            default:
                return Accept(new(known));
        }
    }

    private static SmtpParse Envelope(SmtpVerb verb, string rest, string keyword, bool submission)
    {
        if (!rest.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)) return Syntax();
        var value = rest.AsSpan(keyword.Length);
        if (value.Length < 2 || value[0] != '<') return Syntax();
        value = value[1..];
        var end = value[0] == '"' ? MailPath.QuotedEnd(value) : 0;
        if (end < 0 || value[end..].IndexOf('>') is not (>= 0 and var close)) return Syntax();
        end += close;
        var path = MailPath.TryParse(value[..end]);
        var parameters = value[(end + 1)..];
        if (!parameters.IsEmpty && parameters[0] != ' ') return Syntax();
        if (path is null) return Refuse(553, "5.1.3", "Not an accepted address");
        if (path.IsNull && verb == SmtpVerb.Rcpt) return Refuse(501, "5.1.3", "A recipient is required");

        long? size = null;
        var body = false;
        var auth = false;
        foreach (var parameter in parameters.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (verb == SmtpVerb.Rcpt) return Unknown();
            var equals = parameter.IndexOf('=');
            var key = (equals < 0 ? parameter : parameter[..equals]).ToUpperInvariant();
            var argument = equals < 0 ? "" : parameter[(equals + 1)..];
            if (key == "SIZE")
            {
                if (size is not null || argument.Length is 0 or > 20 || !argument.All(char.IsAsciiDigit)) return Syntax();
                size = long.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var declared)
                    ? declared : long.MaxValue;
            }
            else if (key == "BODY")
            {
                if (body || argument.ToUpperInvariant() is not ("7BIT" or "8BITMIME")) return Syntax();
                body = true;
            }
            else if (key == "AUTH" && submission)
            {
                if (auth || argument.Length == 0) return Syntax();
                auth = true;
            }
            else return Unknown();
        }
        return Accept(new(verb, Path: path, Size: size));

        static SmtpParse Unknown() => Refuse(555, "5.5.4", "Parameter not supported");
    }

    private static bool IsClientName(string value)
    {
        if (value.StartsWith('[') && value.EndsWith(']'))
            return value.Length is > 2 and <= 64 &&
                value[1..^1].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or ':');
        return MailPath.IsDomain(value.EndsWith('.') ? value.AsSpan(0, value.Length - 1) : value);
    }

    private static SmtpParse Accept(SmtpCommand command) => new(command, null);
    private static SmtpParse Syntax() => Refuse(501, "5.5.4", "Syntax error in parameters");
    private static SmtpParse Refuse(int code, string enhanced, string text) => new(null, new(code, enhanced, text));
}
