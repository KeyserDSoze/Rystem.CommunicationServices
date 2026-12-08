using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public enum DsnLocalReply : byte { Rejected=0, Applied=1, Retry=2 }

// Local deployment boundary. The containing directory and its ancestors must be
// provisioned by the operator and inaccessible to untrusted users.
public sealed class DsnLocalChannel : IDisposable
{
    public const string SocketName="dsn.sock";
    public static readonly TimeSpan RequestTimeout=TimeSpan.FromSeconds(30);
    private readonly Socket listener;

    private DsnLocalChannel(Socket listener)=>this.listener=listener;

    public static DsnLocalChannel Bind(string? directory)
    {
        if(!OperatingSystem.IsLinux()) throw new InvalidOperationException("DSN local intake requires Linux.");
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("DSN intake requires an explicit private socket directory.");
        var path=Path.Combine(Path.GetFullPath(directory),SocketName);
        if(Encoding.UTF8.GetByteCount(path)>100)
            throw new InvalidOperationException("DSN intake socket path is too long.");
        var folder=new DirectoryInfo(Path.GetDirectoryName(path)!);
        if(!folder.Exists || folder.LinkTarget is not null ||
            File.GetUnixFileMode(folder.FullName)!=(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw new InvalidOperationException("DSN intake requires an existing non-symlink directory with mode 0700.");

        var socket=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
        try
        {
            // Never unlink an existing socket or other file to make bind succeed.
            socket.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path,UnixFileMode.UserRead | UnixFileMode.UserWrite);
            socket.Listen(8);
            return new(socket);
        }
        catch(Exception)
        {
            socket.Dispose();
            throw new InvalidOperationException("Unable to bind the private DSN intake socket.");
        }
    }

    public async Task AcceptOneAsync(Func<ReadOnlyMemory<byte>,CancellationToken,Task<DsnIntakeResult>> apply,
        CancellationToken stoppingToken)
    {
        using var peer=await listener.AcceptAsync(stoppingToken);
        using var stream=new NetworkStream(peer,ownsSocket:false);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            var reply=await ReadAndApplyAsync(stream,apply,deadline.Token);
            await stream.WriteAsync(new byte[]{(byte)reply},deadline.Token);
        }
        catch(OperationCanceledException) when(deadline.IsCancellationRequested) { }
        catch(IOException) { }
        catch(SocketException) { }
    }

    // One uint32 little-endian length and one frame, followed by client write-side EOF.
    // No acknowledgement until the authenticated application returns.
    public static async Task<DsnLocalReply> ReadAndApplyAsync(Stream input,
        Func<ReadOnlyMemory<byte>,CancellationToken,Task<DsnIntakeResult>> apply,CancellationToken ct)
    {
        byte[]? packet=null;
        try
        {
            var prefix=new byte[4];
            await input.ReadExactlyAsync(prefix,ct);
            var length=BinaryPrimitives.ReadUInt32LittleEndian(prefix);
            if(length is <1 or >HmacRelayAttestationVerifier.MaximumPacketBytes) return DsnLocalReply.Rejected;
            packet=new byte[(int)length];
            await input.ReadExactlyAsync(packet,ct);
            if(await input.ReadAsync(prefix.AsMemory(0,1),ct)!=0) return DsnLocalReply.Rejected;
            ct.ThrowIfCancellationRequested();
            try
            {
                var result=await apply(packet,ct);
                return result.Status switch
                {
                    DsnIntakeStatus.Applied=>DsnLocalReply.Applied,
                    DsnIntakeStatus.Rejected=>DsnLocalReply.Rejected,
                    _=>DsnLocalReply.Retry
                };
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
            catch(Exception) { return DsnLocalReply.Retry; }
        }
        catch(EndOfStreamException) { return DsnLocalReply.Rejected; }
        finally { if(packet is not null) CryptographicOperations.ZeroMemory(packet); }
    }

    public void Dispose()=>listener.Dispose();
}
