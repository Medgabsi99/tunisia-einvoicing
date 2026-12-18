using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Submission.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class AddSubmissionResubmitTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_resubmitted_at",
                schema: "submission",
                table: "submissions",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "last_resubmitted_by_user_id",
                schema: "submission",
                table: "submissions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "resubmit_count",
                schema: "submission",
                table: "submissions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "CK_submissions_resubmit_count",
                schema: "submission",
                table: "submissions",
                sql: "resubmit_count >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_submissions_resubmit_count",
                schema: "submission",
                table: "submissions");

            migrationBuilder.DropColumn(
                name: "last_resubmitted_at",
                schema: "submission",
                table: "submissions");

            migrationBuilder.DropColumn(
                name: "last_resubmitted_by_user_id",
                schema: "submission",
                table: "submissions");

            migrationBuilder.DropColumn(
                name: "resubmit_count",
                schema: "submission",
                table: "submissions");
        }
    }
}
