using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>One LISTEN connection for the whole process, shared by all sessions. Only mailbox identifiers travel.</summary>
public sealed class PostgresMailboxNotifications : BackgroundService, IMailboxNotifications
{
    private readonly Func<NpgsqlConnection> connect;
    private readonly ILogger logger;

    public PostgresMailboxNotifications(string connectionString, ILogger logger)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, KeepAlive = 30 }.ConnectionString;
        connect = () => new NpgsqlConnection(settings);
        this.logger = logger;
    }

    /// <summary>For connections authenticated by the source itself, such as with a token. It should not pool.</summary>
    public PostgresMailboxNotifications(NpgsqlDataSource source, ILogger logger)
    {
        connect = source.CreateConnection;
        this.logger = logger;
    }

    private readonly Dictionary<Guid, HashSet<Subscription>> subscriptions = [];
    private readonly TaskCompletionSource listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the first LISTEN is in place.</summary>
    public Task Listening => listening.Task;

    public IMailboxSubscription Subscribe(Guid mailboxId)
    {
        var subscription = new Subscription(this, mailboxId);
        lock (subscriptions)
        {
            if (!subscriptions.TryGetValue(mailboxId, out var set)) subscriptions[mailboxId] = set = [];
            set.Add(subscription);
        }
        return subscription;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pause = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = connect();
                await connection.OpenAsync(stoppingToken);
                connection.Notification += (_, e) =>
                {
                    var colon = e.Payload.IndexOf(':');
                    if (colon > 0 && Guid.TryParseExact(e.Payload.AsSpan(0, colon), "D", out var mailbox)) Signal(mailbox);
                };
                await using (var listen = new NpgsqlCommand("LISTEN rystem_mail", connection))
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                listening.TrySetResult();
                pause = TimeSpan.FromSeconds(1);
                // Whatever happened while nobody listened is looked at now.
                Signal(null);
                while (true) await connection.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning("Mailbox notifications are interrupted: {Error}.", ex.GetType().Name);
                try { await Task.Delay(pause, stoppingToken); }
                catch (OperationCanceledException) { return; }
                pause = TimeSpan.FromSeconds(Math.Min(pause.TotalSeconds * 2, 30));
            }
        }
    }

    private void Signal(Guid? mailbox)
    {
        Subscription[] woken;
        lock (subscriptions)
            woken = mailbox is { } id
                ? subscriptions.TryGetValue(id, out var set) ? [.. set] : []
                : subscriptions.Values.SelectMany(x => x).ToArray();
        foreach (var subscription in woken) subscription.Wake();
    }

    private sealed class Subscription(PostgresMailboxNotifications owner, Guid mailbox) : IMailboxSubscription
    {
        private volatile TaskCompletionSource signal = New();

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Changed => signal.Task;
        public void Wake() => signal.TrySetResult();

        public void Reset()
        {
            if (signal.Task.IsCompleted) signal = New();
        }

        public void Dispose()
        {
            lock (owner.subscriptions)
            {
                if (!owner.subscriptions.TryGetValue(mailbox, out var set)) return;
                set.Remove(this);
                if (set.Count == 0) owner.subscriptions.Remove(mailbox);
            }
        }
    }
}
