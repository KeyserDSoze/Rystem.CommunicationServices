namespace Rystem.CommunicationServices.Business.Email;

/// <summary>A message too large to keep in managed memory (001-FR-014). It can be read any number of times, from
/// anywhere, until it is disposed.</summary>
public interface IOutboundMime : IDisposable
{
    long Length { get; }

    /// <summary>A read-only, seekable view from the start.</summary>
    Stream Open();
}
