using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Collector-side primitive; deploy only in a separately trusted evidence producer.
/// The caller MUST independently verify the relay-owned outcome before calling this method.
/// This class never obtains evidence from an untrusted message or authenticates remote SMTP facts.</summary>
public sealed class HmacRelayAttestationProducer : IDisposable
{
    private readonly string collector;
    private readonly byte[] key;
    private readonly TimeProvider clock;
    private readonly object gate=new();
    private bool disposed;

    public HmacRelayAttestationProducer(string collector,byte[] key,TimeProvider clock)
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

    // The returned packet is sensitive. Caller owns it and must clear it after delivery.
    public byte[]? Create(RelayOutcomeEvidence evidence,ReadOnlyMemory<byte> wire)
    {
        if(evidence is null || evidence.FeedbackToken==Guid.Empty ||
            evidence.Outcomes is not {Count:>=1 and <=20} ||
            wire.Length is <1 or >HmacRelayAttestationVerifier.MaximumWireBytes) return null;
        var snapshot=wire.ToArray();
        byte[]? body=null;
        using var buffer=new MemoryStream();
        try
        {
            // Bounded defensive snapshot of independently supplied evidence, never derive it from MIME.
            var outcomes=evidence.Outcomes.Take(21).ToArray();
            if(outcomes.Length is <1 or >20) return null;
            var expected=new Dictionary<string,DsnRecipient>(StringComparer.Ordinal);
            foreach(var item in outcomes)
                if(item is null || item.Address is not {Length:>=1 and <=254} ||
                    !string.Equals(SenderAddress.Normalize(item.Address),item.Address,StringComparison.Ordinal) ||
                    item.Status is not {Length:>=1 and <=9} ||
                    !Enum.IsDefined(item.Action) || !expected.TryAdd(item.Address,item)) return null;
            var machine=new DsnMimeExtractor().ExtractMachineReport(snapshot);
            if(machine is null) return null;
            DeliveryStatusReport? report;
            try { report=new DeliveryStatusReportParser().Parse(machine); }
            finally { CryptographicOperations.ZeroMemory(machine); }
            if(report is null || !string.Equals(report.OriginalEnvelopeId,evidence.FeedbackToken.ToString("N"),StringComparison.Ordinal) ||
                report.Recipients.Count!=outcomes.Length) return null;
            foreach(var item in report.Recipients)
                if(!expected.Remove(item.Address,out var attested) || attested!=item) return null;
            if(expected.Count!=0) return null;

            using(var writer=new BinaryWriter(buffer,Encoding.ASCII,leaveOpen:true))
            {
                writer.Write("RYSTEM-DSN-1\0"u8);
                writer.Write((byte)collector.Length);
                writer.Write(Encoding.ASCII.GetBytes(collector));
                writer.Write(clock.GetUtcNow().ToUnixTimeSeconds());
                writer.Write(Encoding.ASCII.GetBytes(evidence.FeedbackToken.ToString("N")));
                writer.Write((byte)outcomes.Length);
                foreach(var item in outcomes)
                {
                    writer.Write((ushort)item.Address.Length);
                    writer.Write(Encoding.ASCII.GetBytes(item.Address));
                    writer.Write(item.Action switch
                    {
                        DsnAction.Failed=>(byte)1,DsnAction.Delayed=>(byte)2,DsnAction.Delivered=>(byte)3,
                        DsnAction.Relayed=>(byte)4,DsnAction.Expanded=>(byte)5,
                        _=>throw new InvalidOperationException("Unsupported relay outcome.")
                    });
                    writer.Write((byte)item.Status.Length);
                    writer.Write(Encoding.ASCII.GetBytes(item.Status));
                }
                writer.Write((uint)snapshot.Length);
                writer.Write(snapshot);
            }
            if(buffer.Length+32>HmacRelayAttestationVerifier.MaximumPacketBytes) return null;
            body=buffer.ToArray();
            var result=new byte[body.Length+32];
            body.CopyTo(result,0);
            lock(gate)
            {
                ObjectDisposedException.ThrowIf(disposed,this);
                HMACSHA256.HashData(key,body,result.AsSpan(body.Length));
            }
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(snapshot);
            if(body is not null) CryptographicOperations.ZeroMemory(body);
            if(buffer.TryGetBuffer(out var segment)) CryptographicOperations.ZeroMemory(segment.AsSpan());
        }
    }

    public override string ToString()=>"HmacRelayAttestationProducer [redacted]";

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
