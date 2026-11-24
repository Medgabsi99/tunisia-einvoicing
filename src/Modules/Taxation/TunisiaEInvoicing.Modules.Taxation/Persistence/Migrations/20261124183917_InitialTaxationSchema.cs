using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Taxation.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialTaxationSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "taxation");

            migrationBuilder.CreateTable(
                name: "fiscal_stamps",
                schema: "taxation",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    effective_from = table.Column<DateOnly>(type: "date", nullable: false),
                    effective_to = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_fiscal_stamps", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "vat_rates",
                schema: "taxation",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    rate = table.Column<decimal>(type: "numeric(5,4)", precision: 5, scale: 4, nullable: false),
                    category = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    effective_from = table.Column<DateOnly>(type: "date", nullable: false),
                    effective_to = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vat_rates", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_fiscal_stamps_effective_from",
                schema: "taxation",
                table: "fiscal_stamps",
                column: "effective_from");

            migrationBuilder.CreateIndex(
                name: "IX_vat_rates_category_effective_from",
                schema: "taxation",
                table: "vat_rates",
                columns: new[] { "category", "effective_from" });

            // Exclusion constraints via btree_gist extension preventing overlapping effective periods
            migrationBuilder.Sql(@"
CREATE EXTENSION IF NOT EXISTS btree_gist;

ALTER TABLE taxation.vat_rates
ADD CONSTRAINT ""EXCL_vat_rates_category_period""
EXCLUDE USING gist (
    category WITH =,
    daterange(effective_from, COALESCE(effective_to, 'infinity'::date), '[]') WITH &&
);

ALTER TABLE taxation.fiscal_stamps
ADD CONSTRAINT ""EXCL_fiscal_stamps_period""
EXCLUDE USING gist (
    daterange(effective_from, COALESCE(effective_to, 'infinity'::date), '[]') WITH &&
);
");

            // Seed data clearly labelled: Development seed sample only (A02).
            migrationBuilder.InsertData(
                schema: "taxation",
                table: "vat_rates",
                columns: new[] { "id", "rate", "category", "effective_from", "effective_to" },
                values: new object[,]
                {
                    { Guid.Parse("11111111-1111-1111-1111-111111111107"), 0.0700m, "REDUCED_7", new DateOnly(2020, 1, 1), null },
                    { Guid.Parse("11111111-1111-1111-1111-111111111113"), 0.1300m, "REDUCED_13", new DateOnly(2020, 1, 1), null },
                    { Guid.Parse("11111111-1111-1111-1111-111111111119"), 0.1900m, "STANDARD_19", new DateOnly(2020, 1, 1), null }
                });

            migrationBuilder.InsertData(
                schema: "taxation",
                table: "fiscal_stamps",
                columns: new[] { "id", "amount", "effective_from", "effective_to" },
                values: new object[,]
                {
                    { Guid.Parse("22222222-2222-2222-2222-222222222201"), 1.000m, new DateOnly(2020, 1, 1), null }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
ALTER TABLE IF EXISTS taxation.vat_rates DROP CONSTRAINT IF EXISTS ""EXCL_vat_rates_category_period"";
ALTER TABLE IF EXISTS taxation.fiscal_stamps DROP CONSTRAINT IF EXISTS ""EXCL_fiscal_stamps_period"";
");

            migrationBuilder.DropTable(
                name: "fiscal_stamps",
                schema: "taxation");

            migrationBuilder.DropTable(
                name: "vat_rates",
                schema: "taxation");
        }
    }
}
