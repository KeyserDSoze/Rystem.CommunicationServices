namespace Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

/// <summary>How Azure is reached. Only tests and the local stack's labelled simulator register another one.</summary>
/// <param name="Simulated">The answers do not come from Azure; the portal says so.</param>
public sealed record AzureDnsHttp(HttpMessageHandler Handler, bool Simulated = false);
