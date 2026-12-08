using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public enum DsnDeliveryResult { Rejected, Applied, Retry, Unconfirmed }

/// <summary>Collector-side local transport. One attempt only; never acknowledges ambiguous response.
/// The operator must protect the directory, socket and ancestors, and use the same dedicated UID.</summary>
public sealed class DsnLocalDeliveryClient
{
    public static readonly TimeSpan DeliveryTimeout=TimeSpan.FromSeconds(35);
    private readonly string directory;
    private readonly string path;

    public DsnLocalDeliveryClient(string directory)
    {
        if(!OperatingSystem.IsLinux()) throw new InvalidOperationException("DSN local delivery requires Linux.");
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Explicit private socket directory required.");
        this.directory=Path.GetFullPath(directory);
        path=Path.Combine(this.directory,"dsn.sock");
        if(Encoding.UTF8.GetByteCount(path)>100) throw new ArgumentException("DSN socket path is too long.");
    }

    public async Task<DsnDeliveryResult> SendAsync(ReadOnlyMemory<byte> packet,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(packet.Length is <1 or >HmacRelayAttestationVerifier.MaximumPacketBytes) return DsnDeliveryResult.Rejected;
        if(!OperatingSystem.IsLinux()) return DsnDeliveryResult.Unconfirmed;
        var snapshot=packet.ToArray();
        try
        {
            var folder=new DirectoryInfo(directory);
            var endpoint=new FileInfo(path);
            if(!folder.Exists || folder.LinkTarget is not null ||
                File.GetUnixFileMode(directory)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute) ||
                endpoint.LinkTarget is not null ||
                File.GetUnixFileMode(path)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite))
                return DsnDeliveryResult.Unconfirmed;
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(DeliveryTimeout);
            using var socket=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path),deadline.Token);
            using var stream=new NetworkStream(socket,ownsSocket:false);
            var prefix=new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(prefix,(uint)snapshot.Length);
            await stream.WriteAsync(prefix,deadline.Token);
            await stream.WriteAsync(snapshot,deadline.Token);
            socket.Shutdown(SocketShutdown.Send);
            var reply=new byte[1];
            if(await stream.ReadAsync(reply,deadline.Token)!=1) return DsnDeliveryResult.Unconfirmed;
            var code=reply[0];
            // The one-byte response must be followed by EOF, not additional data.
            if(await stream.ReadAsync(reply,deadline.Token)!=0) return DsnDeliveryResult.Unconfirmed;
            return code switch
            {
                0=>DsnDeliveryResult.Rejected,1=>DsnDeliveryResult.Applied,2=>DsnDeliveryResult.Retry,
                _=>DsnDeliveryResult.Unconfirmed
            };
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(OperationCanceledException) { return DsnDeliveryResult.Unconfirmed; }
        catch(IOException) { return DsnDeliveryResult.Unconfirmed; }
        catch(SocketException) { return DsnDeliveryResult.Unconfirmed; }
        catch(UnauthorizedAccessException) { return DsnDeliveryResult.Unconfirmed; }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    public override string ToString()=>"DsnLocalDeliveryClient [redacted]";
}
