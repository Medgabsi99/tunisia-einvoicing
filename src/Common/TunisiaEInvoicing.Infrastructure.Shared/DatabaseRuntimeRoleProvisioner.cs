namespace TunisiaEInvoicing.Infrastructure.Shared;

using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

/// <summary>
/// Idempotently creates/updates the non-owner PostgreSQL runtime role and reconciles
/// schema/table/sequence/function privileges as the migration owner role (ADR 0015).
/// </summary>
public static partial class DatabaseRuntimeRoleProvisioner
{
    public const string DefaultRuntimeRoleName = "tunisia_app";

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidIdentifierRegex();

    public static string ValidateRuntimeRoleName(string roleName)
    {
        if (string.IsNullOrWhiteSpace(roleName))
        {
            throw new InvalidOperationException("Runtime database role name must not be empty.");
        }

        var normalized = roleName.Trim();
        if (!ValidIdentifierRegex().IsMatch(normalized))
        {
            throw new InvalidOperationException(
                $"Invalid PostgreSQL runtime role identifier '{normalized}'. Expected lower-case snake_case matching '^[a-z_][a-z0-9_]{{0,62}}$'.");
        }

        if (string.Equals(normalized, "postgres", StringComparison.Ordinal) ||
            normalized.StartsWith("pg_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Runtime database role '{normalized}' cannot use a privileged or reserved PostgreSQL role name.");
        }

        return normalized;
    }

    public static async Task ApplyAsync(
        string migrationsConnectionString,
        string runtimeRoleName,
        string runtimePassword,
        bool requireAllModuleSchemas = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(migrationsConnectionString);

        var validatedRole = ValidateRuntimeRoleName(runtimeRoleName);
        if (string.IsNullOrWhiteSpace(runtimePassword))
        {
            throw new InvalidOperationException(
                "Runtime database password (RUNTIME_DB_PASSWORD) is required when provisioning the runtime role.");
        }

        await using var conn = new NpgsqlConnection(migrationsConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var setCmd = conn.CreateCommand())
            {
                setCmd.Transaction = tx;
                setCmd.CommandText = @"
SELECT
    set_config('tunisia.runtime_user', @roleName, true),
    set_config('tunisia.runtime_pwd', @rolePassword, true),
    set_config('tunisia.require_all_schemas', @requireAll, true);";
                setCmd.Parameters.AddWithValue("@roleName", validatedRole);
                setCmd.Parameters.AddWithValue("@rolePassword", runtimePassword);
                setCmd.Parameters.AddWithValue("@requireAll", requireAllModuleSchemas ? "true" : "false");
                await setCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var ddlCmd = conn.CreateCommand())
            {
                ddlCmd.Transaction = tx;
                ddlCmd.CommandText = @"
DO $$
DECLARE
    v_role text := current_setting('tunisia.runtime_user');
    v_pwd text := current_setting('tunisia.runtime_pwd');
    v_db text := current_database();
    v_owner text := current_user;
    v_require_all boolean := (current_setting('tunisia.require_all_schemas') = 'true');
    v_schema text;
    v_schemas text[] := ARRAY['invoicing', 'taxation', 'audit', 'identity', 'submission'];
BEGIN
    IF v_role = v_owner OR v_role = 'postgres' OR v_role LIKE 'pg\_%' ESCAPE '\' THEN
        RAISE EXCEPTION 'Runtime role % must not equal migration owner % or a system role.', v_role, v_owner;
    END IF;

    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = v_role) THEN
        EXECUTE format(
            'CREATE ROLE %I WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS NOREPLICATION PASSWORD %L',
            v_role, v_pwd);
    ELSE
        EXECUTE format(
            'ALTER ROLE %I WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS NOREPLICATION PASSWORD %L',
            v_role, v_pwd);
    END IF;

    -- Lock down database/public privileges and ensure runtime role holds CONNECT only.
    EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', v_db);
    EXECUTE format('REVOKE ALL ON DATABASE %I FROM %I', v_db, v_role);
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I', v_db, v_role);

    REVOKE ALL ON SCHEMA public FROM PUBLIC;
    EXECUTE format('REVOKE ALL ON SCHEMA public FROM %I', v_role);
    EXECUTE format('GRANT USAGE ON SCHEMA public TO %I', v_role);

    FOREACH v_schema IN ARRAY v_schemas LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = v_schema) THEN
            IF v_require_all THEN
                RAISE EXCEPTION 'Expected module schema % does not exist before runtime grant provisioning.', v_schema;
            END IF;
            CONTINUE;
        END IF;

        -- Remove any implicit PUBLIC access and reset runtime role grants before applying least-privilege grants.
        EXECUTE format('REVOKE ALL ON SCHEMA %I FROM PUBLIC', v_schema);
        EXECUTE format('REVOKE ALL ON ALL TABLES IN SCHEMA %I FROM PUBLIC', v_schema);
        EXECUTE format('REVOKE ALL ON ALL SEQUENCES IN SCHEMA %I FROM PUBLIC', v_schema);
        EXECUTE format('REVOKE ALL ON ALL FUNCTIONS IN SCHEMA %I FROM PUBLIC', v_schema);

        EXECUTE format('REVOKE ALL ON SCHEMA %I FROM %I', v_schema, v_role);
        EXECUTE format('REVOKE ALL ON ALL TABLES IN SCHEMA %I FROM %I', v_schema, v_role);
        EXECUTE format('REVOKE ALL ON ALL SEQUENCES IN SCHEMA %I FROM %I', v_schema, v_role);
        EXECUTE format('REVOKE ALL ON ALL FUNCTIONS IN SCHEMA %I FROM %I', v_schema, v_role);

        -- Schema lookup only; never grant CREATE to the runtime role.
        EXECUTE format('GRANT USAGE ON SCHEMA %I TO %I', v_schema, v_role);

        -- Ensure future tables/sequences/functions added by subsequent owner migrations fail closed
        -- rather than inheriting over-broad default grants.
        EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA %I REVOKE ALL ON TABLES FROM PUBLIC', v_owner, v_schema);
        EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA %I REVOKE ALL ON TABLES FROM %I', v_owner, v_schema, v_role);
        EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA %I REVOKE ALL ON SEQUENCES FROM PUBLIC', v_owner, v_schema);
        EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA %I REVOKE ALL ON SEQUENCES FROM %I', v_owner, v_schema, v_role);
        EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA %I REVOKE ALL ON FUNCTIONS FROM PUBLIC', v_owner, v_schema);
        EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA %I REVOKE ALL ON FUNCTIONS FROM %I', v_owner, v_schema, v_role);
    END LOOP;

    -- Identity: runtime reads and updates lockout/deactivation state only (dev seeding runs as owner during --migrate).
    IF to_regclass('identity.users') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, UPDATE ON TABLE identity.users TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table identity.users';
    END IF;

    -- Audit: append-only log writes (SELECT, INSERT) and head reads (SELECT; chain trigger runs SECURITY DEFINER).
    IF to_regclass('audit.audit_logs') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, INSERT ON TABLE audit.audit_logs TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table audit.audit_logs';
    END IF;

    IF to_regclass('audit.audit_chain_heads') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT ON TABLE audit.audit_chain_heads TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table audit.audit_chain_heads';
    END IF;

    -- Taxation: read-only tax reference tables at runtime.
    IF to_regclass('taxation.vat_rates') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT ON TABLE taxation.vat_rates TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table taxation.vat_rates';
    END IF;

    IF to_regclass('taxation.fiscal_stamps') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT ON TABLE taxation.fiscal_stamps TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table taxation.fiscal_stamps';
    END IF;

    -- Invoicing: derived directly from repository/worker code paths; no runtime DELETE on invoices.
    IF to_regclass('invoicing.invoices') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, INSERT, UPDATE ON TABLE invoicing.invoices TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table invoicing.invoices';
    END IF;

    IF to_regclass('invoicing.invoice_lines') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, INSERT, DELETE ON TABLE invoicing.invoice_lines TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table invoicing.invoice_lines';
    END IF;

    IF to_regclass('invoicing.number_sequences') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, INSERT, UPDATE ON TABLE invoicing.number_sequences TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table invoicing.number_sequences';
    END IF;

    IF to_regclass('invoicing.outbox_messages') IS NOT NULL THEN
        EXECUTE format('GRANT INSERT ON TABLE invoicing.outbox_messages TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table invoicing.outbox_messages';
    END IF;

    IF to_regclass('invoicing.tenant_profiles') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, INSERT, UPDATE ON TABLE invoicing.tenant_profiles TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table invoicing.tenant_profiles';
    END IF;

    IF to_regclass('invoicing.idempotency_keys') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, INSERT, DELETE ON TABLE invoicing.idempotency_keys TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table invoicing.idempotency_keys';
    END IF;

    -- Submission: queue enqueue, claim, status update, and admin resubmit.
    IF to_regclass('submission.submissions') IS NOT NULL THEN
        EXECUTE format('GRANT SELECT, INSERT, UPDATE ON TABLE submission.submissions TO %I', v_role);
    ELSIF v_require_all THEN
        RAISE EXCEPTION 'Missing expected table submission.submissions';
    END IF;
END
$$;";
                await ddlCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var clearCmd = conn.CreateCommand())
            {
                clearCmd.Transaction = tx;
                clearCmd.CommandText = "SELECT set_config('tunisia.runtime_pwd', '', true);";
                await clearCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
