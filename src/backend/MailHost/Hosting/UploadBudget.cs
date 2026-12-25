namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>How much of the uploads being received this process holds at once, in memory or in the temporary folder:
/// for everybody and for each user, so that no user can fill what all of them share.</summary>
public sealed class UploadBudget(long total, long perPrincipal)
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, long> principals = [];
    private long used;

    /// <returns>The room, free again once disposed, or null when the user or everybody together holds too much.</returns>
    public IDisposable? Reserve(Guid principal, long bytes)
    {
        lock (gate)
        {
            var held = principals.GetValueOrDefault(principal);
            if (bytes > total - used || bytes > perPrincipal - held) return null;
            used += bytes;
            principals[principal] = held + bytes;
        }
        return new Room(this, principal, bytes);
    }

    private void Release(Guid principal, long bytes)
    {
        lock (gate)
        {
            used -= bytes;
            if ((principals[principal] -= bytes) == 0) principals.Remove(principal);
        }
    }

    private sealed class Room(UploadBudget owner, Guid principal, long bytes) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) owner.Release(principal, bytes);
        }
    }
}
