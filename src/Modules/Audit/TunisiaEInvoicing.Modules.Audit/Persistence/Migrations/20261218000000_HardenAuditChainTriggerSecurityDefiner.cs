using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Audit.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class HardenAuditChainTriggerSecurityDefiner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Execute the insert hash-chain trigger with the table owner's privileges and a pinned search_path
            // so the non-owner runtime role only needs SELECT + INSERT on audit.audit_logs and SELECT on audit.audit_chain_heads.
            migrationBuilder.Sql(@"
ALTER FUNCTION audit.chain_audit_log_on_insert()
    SECURITY DEFINER
    SET search_path = audit, pg_catalog, pg_temp;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
ALTER FUNCTION audit.chain_audit_log_on_insert()
    SECURITY INVOKER
    RESET search_path;
");
        }
    }
}
