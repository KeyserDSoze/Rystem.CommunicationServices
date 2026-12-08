using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>One deployment-configured collector identity and independent 256-bit secret.
/// Verifies bounded v1 binary frames before parsing any field or MIME.
/// No public listener and no attestation minted from untrusted DSN input.</summary>
public sealed class HmacRelayAttestationVerifier : IRelayAttestationVerifier, IDisposable
{
    public const int MaximumPacketBytes=140*1024;
    public const int MaximumWireBytes=128*1024;
    private static readonly byte[] Magic="RYSTEM-DSN-1\0"u8.ToArray();
    private readonly string collector;
    private readonly byte[] key;
    private readonly TimeProvider clock;
    private readonly object gate=new();
    private bool disposed;

    public HmacRelayAttestationVerifier(string collector,byte[] key,TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if(collector is not {Length:>=1 and <=64} ||
            collector.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.') ||
            key is not {Length:32})
            throw new ArgumentException("Invalid relay attestation configuration.");
        this.collector=collector;
        this.key=(byte[])key.Clone();
        this.clock=clock;
    }

    public AuthenticatedRelayReport? Verify(ReadOnlyMemory<byte> packet)
    {
        if(packet.Length<=Magic.Length+32 || packet.Length>MaximumPacketBytes) return null;
        // Snapshot before authentication to prevent a mutable caller from swapping verified bytes.
        var copy=packet.ToArray();
        try
        {
            var signedLength=copy.Length-32;
            Span<byte> actual=stackalloc byte[32];
            lock(gate)
            {
                ObjectDisposedException.ThrowIf(disposed,this);
                HMACSHA256.HashData(key,copy.AsSpan(0,signedLength),actual);
            }
            var valid=CryptographicOperations.FixedTimeEquals(actual,copy.AsSpan(signedLength));
            CryptographicOperations.ZeroMemory(actual);
            if(!valid) return null;
            using var stream=new MemoryStream(copy,0,signedLength,writable:false);
            using var reader=new BinaryReader(stream,Encoding.ASCII);
            if(!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic)) return null;
            if(!string.Equals(ReadAscii(reader,reader.ReadByte(),64),collector,StringComparison.Ordinal)) return null;
            var issued=reader.ReadInt64();
            var now=clock.GetUtcNow().ToUnixTimeSeconds();
            // The timestamp attests issuance freshness, not the age of the remote outcome.
            if(issued<now-300 || issued>now+30) return null;
            var tokenText=ReadAscii(reader,32,32);
            if(!Guid.TryParseExact(tokenText,"N",out var token) || token==Guid.Empty ||
                !string.Equals(tokenText,token.ToString("N"),StringComparison.Ordinal)) return null;
            var count=reader.ReadByte();
            if(count is <1 or >20) return null;
            var outcomes=new List<DsnRecipient>(count);
            var seen=new HashSet<string>(StringComparer.Ordinal);
            for(var i=0;i<count;i++)
            {
                var address=ReadAscii(reader,reader.ReadUInt16(),254);
                if(address is null || !string.Equals(SenderAddress.Normalize(address),address,StringComparison.Ordinal) ||
                    !seen.Add(address)) return null;
                DsnAction? action=reader.ReadByte() switch
                {
                    1=>DsnAction.Failed,2=>DsnAction.Delayed,3=>DsnAction.Delivered,
                    4=>DsnAction.Relayed,5=>DsnAction.Expanded,_=>null
                };
                var status=ReadAscii(reader,reader.ReadByte(),9);
                if(action is null || status is null || !ValidStatus(action.Value,status)) return null;
                outcomes.Add(new(address,action.Value,status));
            }
            var length=reader.ReadUInt32();
            if(length is <1 or >MaximumWireBytes || stream.Length-stream.Position!=length) return null;
            var wire=reader.ReadBytes((int)length);
            if(wire.Length!=length) return null;
            return new(new(token,outcomes.AsReadOnly()),wire);
        }
        catch(EndOfStreamException) { return null; }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    private static string? ReadAscii(BinaryReader reader,int length,int maximum)
    {
        if(length is <1 || length>maximum) return null;
        var bytes=reader.ReadBytes(length);
        return bytes.Length==length && bytes.All(c=>c is >=33 and <=126)?Encoding.ASCII.GetString(bytes):null;
    }

    private static bool ValidStatus(DsnAction action,string status)
    {
        var parts=status.Split('.');
        if(parts.Length!=3 || parts[0] is not ("2" or "4" or "5") ||
            parts.Skip(1).Any(p=>p.Length is <1 or >3 || !p.All(char.IsAsciiDigit) || p.Length>1 && p[0]=='0')) return false;
        return action switch
        {
            DsnAction.Failed=>parts[0] is "4" or "5",
            DsnAction.Delayed=>parts[0]=="4",
            _=>parts[0]=="2"
        };
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed) return;
            disposed=true;
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
