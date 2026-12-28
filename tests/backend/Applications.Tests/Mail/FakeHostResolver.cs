using System.Collections.Concurrent;
using System.Net;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Scripted name resolution: nothing here depends on the Internet.</summary>
public sealed class FakeHostResolver : IHostResolver
{
    public Dictionary<string, string[]> Records { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["localhost"] = ["127.0.0.1"],
        ["relay.lab.test"] = ["127.0.0.1"],
        ["smtp.example.com"] = ["93.184.215.14"],
        ["rebound.example.com"] = ["93.184.215.14", "10.1.2.3"]
    };

    /// <summary>The names it was asked for.</summary>
    public ConcurrentQueue<string> Asked { get; } = new();

    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        Asked.Enqueue(host);
        return Task.FromResult<IReadOnlyList<IPAddress>>(Records.TryGetValue(host, out var addresses)
            ? addresses.Select(IPAddress.Parse).ToArray() : []);
    }
}
