using System.Collections.Concurrent;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>How many connections each signed-in user holds on this node.</summary>
public sealed class PrincipalConnections(int maximum)
{
    private readonly ConcurrentDictionary<Guid, int> principals = new();

    /// <returns>One of the principal's connections, or null when it holds as many as it may.</returns>
    public IDisposable? Enter(Guid principal)
    {
        while (true)
        {
            var held = principals.GetOrAdd(principal, 0);
            if (held >= maximum) return null;
            if (principals.TryUpdate(principal, held + 1, held)) return new Lease(this, principal);
        }
    }

    private sealed class Lease(PrincipalConnections owner, Guid principal) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            while (owner.principals.TryGetValue(principal, out var held))
                if (held <= 1 ? owner.principals.TryRemove(new(principal, held)) : owner.principals.TryUpdate(principal, held - 1, held))
                    return;
        }
    }
}
