namespace Rystem.CommunicationServices.Domains.Email;

public sealed record DkimKeyIdentity(Guid TenantId, Guid DomainId, Guid KeyId, string DomainName)
{
    public string Selector => "s" + KeyId.ToString("N");
    public string TxtName => Selector + "._domainkey." + DomainName;
}

public sealed record DkimPublicKey(DkimKeyIdentity Identity, string PublicKey)
{
    public string TxtValue => "v=DKIM1; k=rsa; h=sha256; p=" + PublicKey;
    public IReadOnlyList<string> TxtSegments => throw new NotImplementedException();
}
