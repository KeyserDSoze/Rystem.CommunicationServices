namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration001
{
    internal const string Sql = """
        CREATE TABLE tenants (
            id uuid PRIMARY KEY CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            name text NOT NULL CHECK (length(name) > 0),
            created_at timestamptz NOT NULL DEFAULT now()
        );

        CREATE TABLE administrators (
            tenant_id uuid NOT NULL REFERENCES tenants(id),
            id uuid NOT NULL CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            username text NOT NULL CHECK (length(username) BETWEEN 1 AND 128),
            password_hash text NOT NULL CHECK (length(password_hash) > 0),
            must_change_password boolean NOT NULL,
            version bigint NOT NULL CHECK (version >= 0),
            is_bootstrap boolean NOT NULL DEFAULT false,
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, username)
        );

        CREATE UNIQUE INDEX administrators_single_bootstrap ON administrators(is_bootstrap) WHERE is_bootstrap;
        """;
}
