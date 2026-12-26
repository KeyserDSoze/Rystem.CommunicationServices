using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Rystem.CommunicationServices.MailHost.Hosting;

public sealed record ListenerSettings(IPAddress Address, int Port)
{
    public ProxyProtocolSettings? Proxy { get; init; }
    public ConnectionLimits Limits { get; init; } = new();
    public TimeSpan Drain { get; init; } = TimeSpan.FromSeconds(120);
    /// <summary>Said to a connection that is over a limit, before it is closed.</summary>
    public byte[] Busy { get; init; } = [];
    /// <summary>Shared by listeners whose connections count together; Limits applies when it is null.</summary>
    public ConnectionLimiter? Limiter { get; init; }
}

/// <summary>Accepts connections, applies the limits and the proxy header, and drains on shutdown (007 host
/// contract). The protocol is the served delegate's business.</summary>
/// <param name="serve">Socket, client address, the signal to finish up and the signal to stop at once.</param>
public sealed class TcpListenerService(ListenerSettings settings,
    Func<Socket, IPAddress, CancellationToken, CancellationToken, Task> serve, TimeProvider time, ILogger logger)
    : IHostedLifecycleService
{
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(10);
    private readonly ConnectionLimiter limiter = settings.Limiter ?? new(settings.Limits, time);
    private readonly CancellationTokenSource draining = new();
    private readonly CancellationTokenSource aborting = new();
    private readonly ConcurrentDictionary<long, Task> open = new();
    private Socket? listener;
    private Task? accepting;
    private long sequence;

    public IPEndPoint? Endpoint { get; private set; }
    public bool Accepting => accepting is { IsCompleted: false } && !draining.IsCancellationRequested;
    public (int Open, int Maximum) Connections => limiter.Node;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var socket = new Socket(settings.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        if (settings.Address.Equals(IPAddress.IPv6Any)) socket.DualMode = true;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Bind(new IPEndPoint(settings.Address, settings.Port));
        socket.Listen(512);
        listener = socket;
        Endpoint = (IPEndPoint)socket.LocalEndPoint!;
        accepting = Task.Run(AcceptAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptAsync()
    {
        while (!draining.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await listener!.AcceptAsync(draining.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                // Out of descriptors or a connection reset before it was taken.
                logger.LogWarning("A connection could not be accepted.");
                await Task.Delay(100, CancellationToken.None);
                continue;
            }
            var id = Interlocked.Increment(ref sequence);
            var node = limiter.EnterNode();
            var task = node is null ? RefuseAsync(socket) : ServeAsync(socket, node);
            open[id] = task;
            _ = task.ContinueWith(_ => open.TryRemove(id, out Task? _), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task ServeAsync(Socket socket, IDisposable node)
    {
        await Task.Yield();
        try
        {
            using var held = node;
            using var connection = socket;
            socket.NoDelay = true;
            var client = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            if (client.IsIPv4MappedToIPv6) client = client.MapToIPv4();
            if (settings.Proxy is { } proxy)
            {
                if (!ProxyProtocolReader.Trusted(proxy, client)) return;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(draining.Token);
                deadline.CancelAfter(HeaderTimeout);
                if (await ProxyProtocolReader.ReadAsync(socket, client, deadline.Token) is not { } named) return;
                client = named;
            }
            using var source = limiter.EnterSource(client);
            if (source is null)
            {
                await SayBusyAsync(socket);
                return;
            }
            await serve(socket, client, draining.Token, aborting.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or EndOfStreamException) { }
        // Only the type: a message could carry what a peer sent.
        catch (Exception ex) { logger.LogError("A connection failed: {Error}.", ex.GetType().Name); }
    }

    private async Task RefuseAsync(Socket socket)
    {
        await Task.Yield();
        try
        {
            using var connection = socket;
            // Behind a proxy nothing may be said before its header.
            if (settings.Proxy is null) await SayBusyAsync(socket);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
    }

    private async Task SayBusyAsync(Socket socket)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.SendAsync(settings.Busy, SocketFlags.None, deadline.Token);
        socket.Shutdown(SocketShutdown.Send);
    }

    // The drain runs before anything is stopped, so that the health port answers while it lasts.
    public Task StoppingAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (listener is null || draining.IsCancellationRequested) return;
        await draining.CancelAsync();
        listener.Dispose();
        if (accepting is not null) await accepting;
        var sessions = Task.WhenAll(open.Values);
        try { await sessions.WaitAsync(settings.Drain, cancellationToken); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            await aborting.CancelAsync();
            await sessions.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        }
    }
}
