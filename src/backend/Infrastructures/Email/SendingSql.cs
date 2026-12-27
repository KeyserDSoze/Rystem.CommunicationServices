using System.Globalization;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>How the database refuses a message over the sending limits, or of a paused organization (015).</summary>
internal static class SendingSql
{
    /// <summary>Null when the error is something else.</summary>
    public static SendingRefusal? Refusal(PostgresException error) => error.SqlState switch
    {
        "RY423" => new(SendingRefusalReason.Paused),
        "RY422" => new(SendingRefusalReason.TooManyRecipients, Number(error.Hint)),
        "RY429" when error.Hint?.Split(':') is [var window, var seconds, var limit] =>
            new(SendingRefusalReason.Limit, Number(limit), window, Number(seconds)),
        _ => null
    };

    private static int Number(string? value) => int.TryParse(value, CultureInfo.InvariantCulture, out var number) ? number : 0;
}
