using IPEndPoint = System.Net.IPEndPoint;
using DnsClient;
using DnsClient.Protocol;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class DnsDomainResolver : IDomainDns
{
    private readonly LookupClient client;
    private readonly bool requireAuthenticatedData;

    public DnsDomainResolver() : this(new LookupClientOptions(), false) { }

    // Only application composition/tests choose a resolver, never an HTTP caller.
    public DnsDomainResolver(IPEndPoint resolver) : this(resolver, false) { }

    public DnsDomainResolver(IPEndPoint resolver, bool requireAuthenticatedData)
        : this(new LookupClientOptions(resolver), requireAuthenticatedData) { }

    private DnsDomainResolver(LookupClientOptions options, bool requireAuthenticatedData)
    {
        this.requireAuthenticatedData = requireAuthenticatedData;
        options.UseCache = false;
        options.UseTcpFallback = true;
        options.RequestDnsSecRecords = requireAuthenticatedData;
        options.Timeout = TimeSpan.FromSeconds(3);
        options.Retries = 0;
        options.ThrowDnsErrors = false;
        client = new LookupClient(options);
    }

    public async Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var response = await client.QueryAsync(name + ".", QueryType.TXT, cancellationToken: timeout.Token);
            if (response.Header.ResultTruncated || (requireAuthenticatedData &&
                (!response.Header.IsAuthenticData || response.Header.IsCheckingDisabled))) return null;
            if (response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain) return [];
            if (response.HasError) return null;
            // Accept only TXT records at the requested owner name, not unrelated records or aliases.
            return response.Answers.OfType<TxtRecord>()
                .Where(record => string.Equals(record.DomainName.Value.TrimEnd('.'), name, StringComparison.OrdinalIgnoreCase))
                .Select(record => string.Concat(record.Text)).ToArray();
        }
        catch (DnsResponseException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }
}
