using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Tells the acceptance what the content filter saw, in settings of its own transaction (015).</summary>
internal static class ContentSql
{
    /// <summary>Raised by the database when the sender was renamed while the message was judged.</summary>
    public const string SenderRenamed = "RY412";

    public static async Task<NpgsqlDataReader> ExecuteAsync(NpgsqlCommand command, EmailSubmission submission,
        CancellationToken ct)
    {
        if (submission.ContentCheck == ContentCheck.None) return await command.ExecuteReaderAsync(ct);
        // One batch is one transaction.
        command.CommandText = """
            SELECT set_config('rystem.content_sender_name',@content_name,true),
                set_config('rystem.content_unchecked',@content_unchecked,true);
            """ + command.CommandText;
        var judged = submission.ContentCheck == ContentCheck.Judged;
        command.Parameters.AddWithValue("content_name", judged ? "n" + submission.SenderName : "");
        command.Parameters.AddWithValue("content_unchecked", judged ? "" : "true");
        var reader = await command.ExecuteReaderAsync(ct);
        await PassSettingsAsync(reader, ct);
        return reader;
    }

    /// <summary>Goes on to the result of the statement after the settings. When that statement failed, the reader is
    /// closed here: nobody else gets it, and left open it keeps its connection.</summary>
    public static async Task PassSettingsAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        try { await reader.NextResultAsync(ct); }
        catch
        {
            await reader.DisposeAsync();
            throw;
        }
    }

    /// <summary>The answer of a pre-check function: the sender's name and the verdict of the sending limits.</summary>
    public static async Task<SendingPrecheck?> PrecheckAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var name = reader.IsDBNull(0) ? null : reader.GetString(0);
        return new(name, reader.GetInt32(1) switch
        {
            0 => null,
            1 => new(SendingRefusalReason.Paused),
            2 => new(SendingRefusalReason.Limit, reader.GetInt32(2), reader.GetString(3), reader.GetInt32(4)),
            _ => new(SendingRefusalReason.TooManyRecipients, reader.GetInt32(2))
        });
    }
}
