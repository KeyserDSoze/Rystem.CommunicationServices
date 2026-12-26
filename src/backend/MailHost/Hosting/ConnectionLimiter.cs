using System.Net;
using System.Net.Sockets;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <param name="PerMinute">New connections a source may open in a minute.</param>
public sealed record ConnectionLimits(int Total = 500, int PerSource = 10, int PerMinute = 60);

/// <summary>Bounds the connections of this node and of each source network (004-FR-021). A source is an IPv4
/// address or an IPv6 /64, which one customer holds.</summary>
public sealed class ConnectionLimiter(ConnectionLimits limits, TimeProvider time)
{
    private const int MaximumSources = 100_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly Dictionary<IPAddress, Source> sources = [];
    private int total;

    /// <summary>Connections held now, and how many this node may hold.</summary>
    public (int Open, int Maximum) Node => (Math.Min(Volatile.Read(ref total), limits.Total), limits.Total);

    private sealed class Source
    {
        public int Open, Recent;
        public long Since;
    }

    /// <summary>One of the node's connections, or null when it holds as many as it may.</summary>
    public IDisposable? EnterNode()
    {
        if (Interlocked.Increment(ref total) <= limits.Total) return new Lease(() => Interlocked.Decrement(ref total));
        Interlocked.Decrement(ref total);
        return null;
    }

    public IDisposable? EnterSource(IPAddress address)
    {
        var key = Network(address);
        lock (sources)
        {
            if (!sources.TryGetValue(key, out var source))
            {
                if (sources.Count >= MaximumSources) Forget();
                if (sources.Count >= MaximumSources) return null;
                sources[key] = source = new() { Since = time.GetTimestamp() };
            }
            if (time.GetElapsedTime(source.Since) >= Window) (source.Recent, source.Since) = (0, time.GetTimestamp());
            if (source.Recent >= limits.PerMinute || source.Open >= limits.PerSource) return null;
            source.Recent++;
            source.Open++;
            return new Lease(() =>
            {
                lock (sources) source.Open--;
            });
        }
    }

    // Sources with nothing open and nothing recent are not worth remembering.
    private void Forget()
    {
        foreach (var (key, source) in sources)
            if (source.Open == 0 && time.GetElapsedTime(source.Since) >= Window) sources.Remove(key);
    }

    private static IPAddress Network(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address;
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? release = release;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }
}
