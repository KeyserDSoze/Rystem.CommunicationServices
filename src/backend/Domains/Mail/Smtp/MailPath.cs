namespace Rystem.CommunicationServices.Domains.Mail.Smtp;

/// <summary>The mailbox of an envelope command. Both parts are empty for the null sender.</summary>
public sealed record MailPath(string LocalPart, string Domain)
{
    private const string AtomSpecials = "!#$%&'*+-/=?^_`{|}~";

    public bool IsNull => LocalPart.Length == 0;
    /// <summary>The address as received, without the angle brackets.</summary>
    public string Address => IsNull ? "" : Domain.Length == 0 ? LocalPart : LocalPart + "@" + Domain;

    /// <summary>The mailbox between the brackets: dot-string or quoted-string, at a host name. Source routes and
    /// address literals are refused; only "Postmaster" may come without a domain.</summary>
    internal static MailPath? TryParse(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return new("", "");
        var at = value[0] == '"' ? QuotedEnd(value) : value.IndexOf('@');
        if (at < 0 || at >= value.Length)
            return value.Equals("postmaster", StringComparison.OrdinalIgnoreCase) ? new(value.ToString(), "") : null;
        var local = value[..at];
        var domain = value[(at + 1)..];
        if (value[at] != '@' || local.Length is 0 or > 64 || local[0] != '"' && !IsDotString(local) || !IsDomain(domain))
            return null;
        return new(local.ToString(), domain.ToString());
    }

    /// <summary>The octet after the closing quote, or -1 when the string is not closed.</summary>
    internal static int QuotedEnd(ReadOnlySpan<char> value)
    {
        for (var i = 1; i < value.Length; i++)
        {
            if (value[i] == '\\') i++;
            else if (value[i] == '"') return i + 1;
        }
        return -1;
    }

    private static bool IsDotString(ReadOnlySpan<char> value)
    {
        var atom = 0;
        foreach (var c in value)
        {
            if (c == '.')
            {
                if (atom == 0) return false;
                atom = 0;
            }
            else if (char.IsAsciiLetterOrDigit(c) || AtomSpecials.Contains(c)) atom++;
            else return false;
        }
        return atom > 0;
    }

    /// <summary>A host name of letter-digit-hyphen labels. Underscores are allowed because real hosts have them.</summary>
    internal static bool IsDomain(ReadOnlySpan<char> value)
    {
        if (value.Length is 0 or > 253) return false;
        foreach (var range in value.Split('.'))
        {
            var label = value[range];
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            foreach (var c in label)
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) return false;
        }
        return true;
    }
}
