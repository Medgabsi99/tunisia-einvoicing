using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Audit.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class AddAuditHashChain : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "audit_chain_heads",
                schema: "audit",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    last_sequence_number = table.Column<long>(type: "bigint", nullable: false),
                    last_entry_hash = table.Column<string>(type: "character(64)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_chain_heads", x => x.tenant_id);
                    table.CheckConstraint("CK_audit_chain_heads_last_hash_hex", "last_entry_hash ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("CK_audit_chain_heads_last_seq", "last_sequence_number >= 0");
                });

            migrationBuilder.AddColumn<long>(
                name: "sequence_number",
                schema: "audit",
                table: "audit_logs",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "previous_hash",
                schema: "audit",
                table: "audit_logs",
                type: "character(64)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "entry_hash",
                schema: "audit",
                table: "audit_logs",
                type: "character(64)",
                nullable: true);

            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION audit.compute_audit_entry_hash(
    p_tenant_id uuid,
    p_sequence_number bigint,
    p_id uuid,
    p_created_at timestamptz,
    p_entity_type text,
    p_entity_id text,
    p_action text,
    p_details text,
    p_previous_hash text)
RETURNS text AS $$
DECLARE
    v_created_utc text;
    v_details_part text;
    v_canonical text;
BEGIN
    v_created_utc := to_char(p_created_at AT TIME ZONE 'UTC', 'YYYY-MM-DD""T""HH24:MI:SS.US""Z""');
    IF p_details IS NULL THEN
        v_details_part := 'NULL';
    ELSE
        v_details_part := octet_length(convert_to(p_details, 'UTF8'))::text || ':' || p_details;
    END IF;

    v_canonical :=
        'audit-v1' || E'\n' ||
        p_tenant_id::text || E'\n' ||
        p_sequence_number::text || E'\n' ||
        p_id::text || E'\n' ||
        v_created_utc || E'\n' ||
        octet_length(convert_to(p_entity_type, 'UTF8'))::text || ':' || p_entity_type || E'\n' ||
        octet_length(convert_to(p_entity_id, 'UTF8'))::text || ':' || p_entity_id || E'\n' ||
        octet_length(convert_to(p_action, 'UTF8'))::text || ':' || p_action || E'\n' ||
        v_details_part || E'\n' ||
        p_previous_hash;

    RETURN encode(sha256(convert_to(v_canonical, 'UTF8')), 'hex');
END;
$$ LANGUAGE plpgsql IMMUTABLE;

ALTER TABLE audit.audit_logs DISABLE TRIGGER trg_audit_logs_append_only;

DO $$
DECLARE
    r_tenant RECORD;
    r_row RECORD;
    v_seq bigint;
    v_prev_hash char(64);
    v_entry_hash char(64);
    v_created_at timestamptz;
BEGIN
    FOR r_tenant IN
        SELECT DISTINCT tenant_id FROM audit.audit_logs ORDER BY tenant_id
    LOOP
        v_seq := 0;
        v_prev_hash := '0000000000000000000000000000000000000000000000000000000000000000';

        FOR r_row IN
            SELECT id, created_at, entity_type, entity_id, action, details
            FROM audit.audit_logs
            WHERE tenant_id = r_tenant.tenant_id
            ORDER BY created_at ASC, id ASC
        LOOP
            v_seq := v_seq + 1;
            v_created_at := date_trunc('microsecond', r_row.created_at);
            v_entry_hash := audit.compute_audit_entry_hash(
                r_tenant.tenant_id,
                v_seq,
                r_row.id,
                v_created_at,
                r_row.entity_type,
                r_row.entity_id,
                r_row.action,
                r_row.details,
                v_prev_hash);

            UPDATE audit.audit_logs
            SET sequence_number = v_seq,
                previous_hash = v_prev_hash,
                entry_hash = v_entry_hash,
                created_at = v_created_at
            WHERE id = r_row.id;

            v_prev_hash := v_entry_hash;
        END LOOP;

        INSERT INTO audit.audit_chain_heads (tenant_id, last_sequence_number, last_entry_hash)
        VALUES (r_tenant.tenant_id, v_seq, v_prev_hash)
        ON CONFLICT (tenant_id) DO UPDATE
        SET last_sequence_number = EXCLUDED.last_sequence_number,
            last_entry_hash = EXCLUDED.last_entry_hash;
    END LOOP;
END $$;

ALTER TABLE audit.audit_logs ENABLE TRIGGER trg_audit_logs_append_only;
");

            migrationBuilder.AlterColumn<long>(
                name: "sequence_number",
                schema: "audit",
                table: "audit_logs",
                type: "bigint",
                nullable: false,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "previous_hash",
                schema: "audit",
                table: "audit_logs",
                type: "character(64)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character(64)",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "entry_hash",
                schema: "audit",
                table: "audit_logs",
                type: "character(64)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character(64)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_audit_logs_tenant_id_sequence_number",
                schema: "audit",
                table: "audit_logs",
                columns: new[] { "tenant_id", "sequence_number" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_audit_logs_entry_hash_hex",
                schema: "audit",
                table: "audit_logs",
                sql: "entry_hash ~ '^[0-9a-f]{64}$'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_audit_logs_previous_hash_hex",
                schema: "audit",
                table: "audit_logs",
                sql: "previous_hash ~ '^[0-9a-f]{64}$'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_audit_logs_sequence_number",
                schema: "audit",
                table: "audit_logs",
                sql: "sequence_number >= 1");

            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION audit.chain_audit_log_on_insert()
RETURNS TRIGGER AS $$
DECLARE
    v_last_seq bigint;
    v_last_hash char(64);
    v_genesis CONSTANT char(64) := '0000000000000000000000000000000000000000000000000000000000000000';
BEGIN
    NEW.created_at := date_trunc('microsecond', NEW.created_at);

    INSERT INTO audit.audit_chain_heads (tenant_id, last_sequence_number, last_entry_hash)
    VALUES (NEW.tenant_id, 0, v_genesis)
    ON CONFLICT (tenant_id) DO NOTHING;

    SELECT last_sequence_number, last_entry_hash
    INTO v_last_seq, v_last_hash
    FROM audit.audit_chain_heads
    WHERE tenant_id = NEW.tenant_id
    FOR UPDATE;

    NEW.sequence_number := v_last_seq + 1;
    NEW.previous_hash := v_last_hash;
    NEW.entry_hash := audit.compute_audit_entry_hash(
        NEW.tenant_id,
        NEW.sequence_number,
        NEW.id,
        NEW.created_at,
        NEW.entity_type,
        NEW.entity_id,
        NEW.action,
        NEW.details,
        NEW.previous_hash);

    UPDATE audit.audit_chain_heads
    SET last_sequence_number = NEW.sequence_number,
        last_entry_hash = NEW.entry_hash
    WHERE tenant_id = NEW.tenant_id;

    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER trg_audit_logs_chain_insert
BEFORE INSERT ON audit.audit_logs
FOR EACH ROW
EXECUTE FUNCTION audit.chain_audit_log_on_insert();

CREATE OR REPLACE FUNCTION audit.prevent_audit_chain_head_delete()
RETURNS TRIGGER AS $$
BEGIN
    RAISE EXCEPTION 'audit_chain_heads table rows cannot be deleted.';
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER trg_audit_chain_heads_no_delete
BEFORE DELETE ON audit.audit_chain_heads
FOR EACH ROW
EXECUTE FUNCTION audit.prevent_audit_chain_head_delete();
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DROP TRIGGER IF EXISTS trg_audit_chain_heads_no_delete ON audit.audit_chain_heads;
DROP FUNCTION IF EXISTS audit.prevent_audit_chain_head_delete();
DROP TRIGGER IF EXISTS trg_audit_logs_chain_insert ON audit.audit_logs;
DROP FUNCTION IF EXISTS audit.chain_audit_log_on_insert();
DROP FUNCTION IF EXISTS audit.compute_audit_entry_hash(uuid, bigint, uuid, timestamptz, text, text, text, text, text);
");

            migrationBuilder.DropCheckConstraint(
                name: "CK_audit_logs_entry_hash_hex",
                schema: "audit",
                table: "audit_logs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_audit_logs_previous_hash_hex",
                schema: "audit",
                table: "audit_logs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_audit_logs_sequence_number",
                schema: "audit",
                table: "audit_logs");

            migrationBuilder.DropIndex(
                name: "IX_audit_logs_tenant_id_sequence_number",
                schema: "audit",
                table: "audit_logs");

            migrationBuilder.DropColumn(
                name: "entry_hash",
                schema: "audit",
                table: "audit_logs");

            migrationBuilder.DropColumn(
                name: "previous_hash",
                schema: "audit",
                table: "audit_logs");

            migrationBuilder.DropColumn(
                name: "sequence_number",
                schema: "audit",
                table: "audit_logs");

            migrationBuilder.DropTable(
                name: "audit_chain_heads",
                schema: "audit");
        }
    }
}
