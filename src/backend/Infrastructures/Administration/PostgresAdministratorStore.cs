using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresAdministratorStore(NpgsqlDataSource dataSource) : IAdministratorStore, IAdministratorRecoveryStore
{
    private const long MigrationLock = 73102011001;
    private const long BootstrapLock = 73102011002;
    public const int SchemaVersion = 79;

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await LockAsync(connection, transaction, MigrationLock, ct);
        await using (var history = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS rystem_schema_migrations (
                version integer PRIMARY KEY,
                applied_at timestamptz NOT NULL DEFAULT now()
            )
            """, connection, transaction))
            await history.ExecuteNonQueryAsync(ct);

        await using var current = new NpgsqlCommand(
            "SELECT COALESCE(max(version), 0) FROM rystem_schema_migrations", connection, transaction);
        var version = (int)(await current.ExecuteScalarAsync(ct))!;
        if (version > SchemaVersion)
            throw new InvalidOperationException("The database schema is newer than this application.");
        if (version == 0)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration001.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (1)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 2)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration002.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (2)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 3)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration003.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (3)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 4)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration004.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (4)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 5)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration005.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (5)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 6)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration006.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (6)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 7)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration007.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (7)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 8)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration008.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (8)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 9)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration009.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (9)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 10)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration010.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (10)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 11)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration011.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (11)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 12)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration012.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (12)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 13)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration013.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (13)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 14)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration014.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (14)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 15)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration015.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (15)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 16)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration016.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (16)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 17)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration017.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (17)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 18)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration018.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (18)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 19)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration019.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (19)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 20)
        {
            await using var migration = new NpgsqlCommand(AdministrationMigration020.Sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (20)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 21)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration021.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (21)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 22)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration022.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (22)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 23)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration023.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (23)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 24)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration024.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (24)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 25)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration025.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (25)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 26)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration026.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (26)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 27)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration027.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (27)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 28)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration028.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (28)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 29)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration029.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (29)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 30)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration030.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (30)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 31)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration031.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (31)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 32)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration032.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (32)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 33)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration033.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (33)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 34)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration034.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (34)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 35)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration035.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (35)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 36)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration036.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (36)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 37)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration037.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (37)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 38)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration038.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (38)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 39)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration039.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (39)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 40)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration040.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (40)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 41)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration041.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (41)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 42)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration042.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (42)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 43)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration043.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (43)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 44)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration044.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (44)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 45)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration045.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (45)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 46)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration046.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (46)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 47)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration047.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (47)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 48)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration048.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (48)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 49)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration049.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (49)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 50)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration050.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (50)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 51)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration051.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (51)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 52)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration052.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (52)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 53)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration053.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (53)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 54)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration054.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (54)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 55)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration055.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (55)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 56)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration056.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (56)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 57)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration057.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (57)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 58)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration058.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (58)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 59)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration059.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (59)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 60)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration060.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (60)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 61)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration061.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (61)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 62)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration062.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (62)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 63)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration063.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (63)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 64)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = (AdministrationMigration064.Sql + AdministrationMigration064Submission.Sql).Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (64)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 65)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration065.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (65)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 66)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration066.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (66)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 67)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration067.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (67)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 68)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration068.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (68)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 69)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration069.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (69)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 70)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration070.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (70)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 71)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration071.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (71)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 72)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration072.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (72)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 73)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = (AdministrationMigration073.Sql + AdministrationMigration073LateUsage.Sql)
                .Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (73)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 74)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration074.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (74)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 75)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration075.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (75)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 76)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration076.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (76)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 77)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration077.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (77)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 78)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration078.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (78)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        if (version < 79)
        {
            await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection, transaction);
            var schema = (string)(await schemaCommand.ExecuteScalarAsync(ct))!;
            using var quoting = new NpgsqlCommandBuilder();
            var sql = AdministrationMigration079.Sql.Replace("__SCHEMA__", quoting.QuoteIdentifier(schema), StringComparison.Ordinal);
            await using var migration = new NpgsqlCommand(sql, connection, transaction);
            await migration.ExecuteNonQueryAsync(ct);
            await using var record = new NpgsqlCommand(
                "INSERT INTO rystem_schema_migrations(version) VALUES (79)", connection, transaction);
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<Administrator?> FindBootstrapAsync(CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT * FROM rystem_find_bootstrap()");
        return await ReadAsync(command, ct);
    }

    public async Task<bool> TryBootstrapAsync(Administrator administrator, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await LockAsync(connection, transaction, BootstrapLock, ct);
        await using var exists = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM administrators WHERE is_bootstrap)", connection, transaction);
        if ((bool)(await exists.ExecuteScalarAsync(ct))!)
        {
            await transaction.CommitAsync(ct);
            return false;
        }

        await using var tenant = new NpgsqlCommand(
            "INSERT INTO tenants(id, name) VALUES (@tenant, 'Default')", connection, transaction);
        tenant.Parameters.AddWithValue("tenant", administrator.TenantId);
        await tenant.ExecuteNonQueryAsync(ct);

        await using var insert = new NpgsqlCommand("""
            INSERT INTO administrators(tenant_id, id, username, password_hash, must_change_password, version, is_bootstrap)
            VALUES (@tenant, @id, @username, @hash, true, 0, true)
            """, connection, transaction);
        insert.Parameters.AddWithValue("tenant", administrator.TenantId);
        insert.Parameters.AddWithValue("id", administrator.Id);
        insert.Parameters.AddWithValue("username", administrator.Username);
        insert.Parameters.AddWithValue("hash", administrator.PasswordHash);
        await insert.ExecuteNonQueryAsync(ct);
        await using var audit = new NpgsqlCommand("""
            INSERT INTO administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
            VALUES (@event, @tenant, @id, @id, 'administrator.bootstrapped')
            """, connection, transaction);
        audit.Parameters.AddWithValue("event", Guid.NewGuid());
        audit.Parameters.AddWithValue("tenant", administrator.TenantId);
        audit.Parameters.AddWithValue("id", administrator.Id);
        await audit.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<Administrator?> FindByUsernameAsync(Guid tenantId, string username, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT * FROM rystem_find_username(@tenant, @username)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("username", username);
        return await ReadAsync(command, ct);
    }

    public async Task<Administrator?> FindAsync(Guid tenantId, Guid administratorId, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT * FROM rystem_find_administrator(@tenant, @id)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("id", administratorId);
        return await ReadAsync(command, ct);
    }

    public async Task<bool> TryReplacePasswordAsync(Guid tenantId, Guid administratorId, long expectedVersion,
        string newHash, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_replace_password(@tenant, @id, @version, @hash)");
        command.Parameters.AddWithValue("hash", newHash);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("id", administratorId);
        command.Parameters.AddWithValue("version", expectedVersion);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<RecoveredAdministrator?> RecoverAsync(Guid? tenantId, string username, string newHash,
        string throttleName, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Recovery never migrates: an older or newer database needs the matching build.
        await using (var current = new NpgsqlCommand(
            "SELECT COALESCE(max(version), 0) FROM rystem_schema_migrations", connection, transaction))
            if ((int)(await current.ExecuteScalarAsync(ct))! != SchemaVersion)
                throw new InvalidOperationException("Database schema version is not supported.");
        RecoveredAdministrator? recovered = null;
        await using (var command = new NpgsqlCommand(
            "SELECT * FROM rystem_recover_administrator(@tenant, @username, @hash, @name)", connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = (object?)tenantId ?? DBNull.Value });
            command.Parameters.AddWithValue("username", username);
            command.Parameters.AddWithValue("hash", newHash);
            command.Parameters.AddWithValue("name", throttleName);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) recovered = new(reader.GetGuid(0), reader.GetGuid(1));
        }
        await transaction.CommitAsync(ct);
        return recovered;
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long key, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<Administrator?> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new Administrator(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetString(3), reader.GetBoolean(4), reader.GetInt64(5), reader.GetBoolean(6))
            : null;
    }
}
