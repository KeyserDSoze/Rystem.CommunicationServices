using System.Buffers;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>The address mailbox providers send complaint reports to (002-FR-052): fbl@ at the bounce host.</summary>
public static class ComplaintAddress
{
    public const string LocalPart = "fbl";

    public static bool TryRead(string? address, out string host)
    {
        host = "";
        var value = address?.ToLowerInvariant() ?? "";
        if (!value.StartsWith(LocalPart + "@", StringComparison.Ordinal) ||
            HostName.Normalize(value[(LocalPart.Length + 1)..]) is not { } name ||
            name.Length != value.Length - LocalPart.Length - 1) return false;
        host = name;
        return true;
    }

    /// <summary>Whether a report written to this address is written to the platform: fbl@ the bounce host, or an
    /// address the operator listed. A provider signs whom it wrote to, so a report written to anybody else was sent on
    /// to the platform by whoever received it.</summary>
    public static bool IsDestination(string? addressee, string? bounceHost, IReadOnlyList<string> listed) =>
        TryRead(addressee, out var host) && host == bounceHost ||
        addressee is not null && listed.Contains(addressee.ToLowerInvariant());
}

/// <summary>A signer the operator believes about complaints: the d= domain of its DKIM signature and, for a provider
/// that signs with the domain its users send from, the only address its reports come from.</summary>
public sealed record FeedbackProvider(string Domain, string? From)
{
    public const int Maximum = 20;

    /// <summary>"signing.domain" or "signing.domain reports@address".</summary>
    public static FeedbackProvider? Parse(string? value)
    {
        var parts = value?.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (parts.Length is 0 or > 2 || HostName.Normalize(parts[0]) is not { } domain) return null;
        if (parts.Length == 1) return new(domain, null);
        return SenderAddress.Normalize(parts[1]) is { } from ? new(domain, from.ToLowerInvariant()) : null;
    }

    public bool Matches(string signingDomain, string? from) => signingDomain == Domain &&
        (From is null || string.Equals(From, from, StringComparison.OrdinalIgnoreCase));

    public override string ToString() => From is null ? Domain : Domain + " " + From;
}

/// <summary>What a complaint report (RFC 5965) says. Nothing of it is believed before its signature is checked.
/// </summary>
/// <param name="Recipients">Original-Rcpt-To, lower case, each once; a provider may leave it out.</param>
/// <param name="ReturnPaths">Original-Mail-From and Return-Path of the reported message.</param>
/// <param name="MessageId">Without angle brackets, when the reported header has exactly one.</param>
/// <param name="FromDomain">Of the reported message, when it is shown.</param>
/// <param name="AmbiguousAuthor">The reported message shows an author, and not one that can be told.</param>
public sealed record AbuseReport(IReadOnlyList<string> Recipients, IReadOnlyList<string> ReturnPaths, string? MessageId,
    string? FromDomain, bool AmbiguousAuthor = false)
{
    public const int MaximumRecipients = 20;

    private static readonly SearchValues<char> Hexadecimal = SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>Whether a header field could be read as a Message-ID the platform writes, however it is folded,
    /// commented or encoded. Only the platform may write one.</summary>
    public static bool MayClaimMessageId(string field)
    {
        var compact = string.Concat(field.Where(x => !char.IsWhiteSpace(x)));
        // An encoded word hides what a reader will decode; it has no place in an identifier (RFC 2047).
        if (compact.Contains("=?", StringComparison.Ordinal)) return true;
        for (var at = compact.IndexOf('@'); at >= 0; at = compact.IndexOf('@', at + 1))
            if (at >= 32 && !compact.AsSpan(at - 32, 32).ContainsAnyExcept(Hexadecimal)) return true;
        return false;
    }

    /// <summary>The message and sender domain of a Message-ID the platform writes: 32 hexadecimal digits.</summary>
    public static bool TryReadMessageId(string? value, out Guid message, out string domain)
    {
        message = default;
        domain = "";
        var id = value?.ToLowerInvariant() ?? "";
        if (id.IndexOf('@') != 32 || !Guid.TryParseExact(id[..32], "N", out var parsed) ||
            HostName.Normalize(id[33..]) is not { } name || name.Length != id.Length - 33) return false;
        (message, domain) = (parsed, name);
        return true;
    }

    public override string ToString() => "AbuseReport [redacted]";
}
