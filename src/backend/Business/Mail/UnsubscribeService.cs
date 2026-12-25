using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Business.Mail;

public interface IUnsubscribeStore
{
    /// <summary>Records the recipient of the link with this token hash; does nothing when there is none.</summary>
    Task ConfirmAsync(byte[] tokenHash, CancellationToken ct);
}

/// <summary>The one-click unsubscribe of a hosted link (002-FR-044). The token is the only credential, and nothing
/// says whether it was known.</summary>
public sealed class UnsubscribeService(IUnsubscribeStore store)
{
    public const string Route = "/api/email/unsubscribe/";
    public const int TokenLength = 43;

    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static bool IsToken(string? token) =>
        token is { Length: TokenLength } && token.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_');

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    public Task ConfirmAsync(string token, CancellationToken ct) =>
        IsToken(token) ? store.ConfirmAsync(Hash(token), ct) : Task.CompletedTask;
}
