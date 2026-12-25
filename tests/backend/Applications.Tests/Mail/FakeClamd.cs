using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Rystem.CommunicationServices.Infrastructures.Scanning;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A clamd stand-in: reads one command (and the stream after zINSTREAM) and answers as told.</summary>
internal sealed class FakeClamd : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly Task serving;
    private readonly CancellationTokenSource stop = new();
    public List<byte> Received { get; } = [];
    public string? Command;
    public string? Answer { get; set; }

    public FakeClamd(string? answer)
    {
        Answer = answer;
        listener.Start();
        serving = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                await using var stream = client.GetStream();
                var command = new List<byte>();
                var one = new byte[1];
                while (await stream.ReadAsync(one, stop.Token) == 1 && one[0] != 0) command.Add(one[0]);
                Command = Encoding.ASCII.GetString(command.ToArray());
                if (Command == "zINSTREAM")
                {
                    var length = new byte[4];
                    while (true)
                    {
                        await stream.ReadExactlyAsync(length, stop.Token);
                        var size = BinaryPrimitives.ReadInt32BigEndian(length);
                        if (size == 0) break;
                        var chunk = new byte[size];
                        await stream.ReadExactlyAsync(chunk, stop.Token);
                        Received.AddRange(chunk);
                    }
                }
                if (Answer is null) await Task.Delay(Timeout.Infinite, stop.Token);
                else await stream.WriteAsync(Encoding.ASCII.GetBytes(Answer + "\0"), stop.Token);
            }
        });
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public ClamdContentScanner Scanner(double seconds = 5) =>
        new(new DnsEndPoint("127.0.0.1", Port), TimeSpan.FromSeconds(seconds));

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        try { await serving; } catch (Exception) { }
    }
}
