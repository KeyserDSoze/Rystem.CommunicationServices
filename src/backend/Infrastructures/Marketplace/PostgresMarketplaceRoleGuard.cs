using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Marketplace;

/// <summary>PostgresMarketplace runs the functions of the hub's events and of the workers, and reads no table.</summary>
public static class PostgresMarketplaceRoleGuard
{
    private static readonly string[] Granted =
    [
        "rystem_marketplace_event()/1", "rystem_marketplace_confirm_claim()/1", "rystem_marketplace_confirm_result()/4",
        "rystem_marketplace_status_claim()/1", "rystem_marketplace_status_apply()/1", "rystem_marketplace_refused()/1",
        "rystem_marketplace_hub_pause()/1",
        "rystem_marketplace_usage_claim()/4", "rystem_marketplace_usage_result()/6",
        "rystem_marketplace_usage_read_claim()/1", "rystem_marketplace_usage_read_apply()/1", "rystem_marketplace_purge()/0"
    ];

    public static Task ValidateAsync(NpgsqlDataSource source, CancellationToken ct) => PostgresMailRoleGuard.ValidateAsync(source,
        Granted, "The marketplace role (PostgresMarketplace) does not have exactly its grants.", ct);
}
