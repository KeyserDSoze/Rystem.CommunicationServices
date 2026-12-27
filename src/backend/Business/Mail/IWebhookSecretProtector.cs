namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>Where a signing secret belongs; an envelope moved elsewhere cannot be read.</summary>
public sealed record WebhookSecretContext(Guid TenantId, Guid EndpointId, Guid SecretId);

public sealed record ProtectedWebhookSecret(string KeyId, byte[] Envelope)
{
    public override string ToString() => "ProtectedWebhookSecret [redacted]";
}

/// <summary>Signing secrets are stored encrypted (003-FR-009).</summary>
public interface IWebhookSecretProtector
{
    ProtectedWebhookSecret Protect(WebhookSecretContext context, ReadOnlySpan<byte> secret);
    byte[] Unprotect(WebhookSecretContext context, ProtectedWebhookSecret value);
}
