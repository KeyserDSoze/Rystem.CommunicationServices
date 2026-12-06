namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>Immutable context; a replacement domain registration must use a new identity.</summary>
public sealed record DkimKeyIdentity(Guid TenantId, Guid DomainId, Guid KeyId, string DomainName)
{
    public string Selector => "s" + KeyId.ToString("N");
    public string TxtName => Selector + "._domainkey." + DomainName;

    public bool IsValid() => TenantId != Guid.Empty && DomainId != Guid.Empty && KeyId != Guid.Empty &&
        DomainName is not null && string.Equals(global::Rystem.CommunicationServices.Domains.Email.DomainName.Normalize(DomainName), DomainName, StringComparison.Ordinal) &&
        TxtName.Length <= 253;
}

public sealed record DkimPublicKey(DkimKeyIdentity Identity, string PublicKey)
{
    public string TxtValue => "v=DKIM1; k=rsa; h=sha256; p=" + PublicKey;

    public bool MatchesPublication(IReadOnlyList<string> records) =>
        records.Count == 1 && string.Equals(records[0], TxtValue, StringComparison.Ordinal);

    // Publish these as character-strings within ONE TXT resource record, not separate records.
    public IReadOnlyList<string> TxtSegments
    {
        get
        {
            var value = TxtValue;
            var segments = new List<string>();
            for (var offset = 0; offset < value.Length; offset += 255)
                segments.Add(value.Substring(offset, Math.Min(255, value.Length - offset)));
            return segments;
        }
    }
}
