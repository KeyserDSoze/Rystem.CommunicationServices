using Npgsql;
using System.Data.Common;
using System.Globalization;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>The connections one replica may hold for one capability. Replicas are added by an autoscaler, so the
/// default is small: Npgsql's own (100) would let a few replicas use up the server.</summary>
public static class DatabasePools
{
    public const int DefaultSize = 10;
    public const int MaximumSize = 200;

    /// <returns>The connection string with its pool size: the setting of the capability, else what the string
    /// states, else the setting for all capabilities, else <see cref="DefaultSize"/>.</returns>
    public static string Bounded(IConfiguration configuration, string name, string connection)
    {
        var all = Size(configuration, "DatabasePools:DefaultMaximumSize");
        var own = Size(configuration, "DatabasePools:Capabilities:" + name);
        var settings = new NpgsqlConnectionStringBuilder(connection);
        var stated = new DbConnectionStringBuilder { ConnectionString = settings.ConnectionString }
            .ContainsKey("Maximum Pool Size");
        if (own is { } chosen) settings.MaxPoolSize = chosen;
        else if (!stated) settings.MaxPoolSize = all ?? DefaultSize;
        return settings.ConnectionString;
    }

    private static int? Size(IConfiguration configuration, string key) => configuration[key] switch
    {
        null => null,
        var text when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var size) &&
            size is >= 1 and <= MaximumSize => size,
        _ => throw new InvalidOperationException($"{key} is between 1 and {MaximumSize}.")
    };
}
