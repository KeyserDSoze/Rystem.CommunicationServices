#if RYSTEM_SIMULATED_PROVIDERS
using Azure.Core;

namespace Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

/// <summary>Sends the management requests to the local stack's stand-in instead of Azure. Compiled only into
/// images built with RystemSimulatedProviders=true.</summary>
public sealed class SimulatedAzureDns(Uri address) : DelegatingHandler(DnsProviderTransport.Shared)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.RequestUri = new Uri(address, request.RequestUri!.PathAndQuery);
        request.Headers.Host = null;
        return base.SendAsync(request, ct);
    }
}

public sealed class SimulatedAzureCredential : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) =>
        new("simulated-token", DateTimeOffset.UtcNow.AddHours(1));
    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) =>
        ValueTask.FromResult(GetToken(context, ct));
}
#endif
