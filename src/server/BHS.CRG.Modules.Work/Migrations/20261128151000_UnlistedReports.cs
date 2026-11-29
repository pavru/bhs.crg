using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class UnlistedReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "unlisted_report_changes",
                schema: "work",
                columns: table => new
                {
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    report_id = table.Column<Guid>(type: "uuid", nullable: false),
                    change_id = table.Column<Guid>(type: "uuid", nullable: false),
                    operation = table.Column<string>(type: "text", nullable: false),
                    device_time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    server_time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_unlisted_report_changes", x => x.seq);
                });

            migrationBuilder.CreateTable(
                name: "unlisted_reports",
                schema: "work",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    employee_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    date = table.Column<DateOnly>(type: "date", nullable: false),
                    shift = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    company_time_zone_id = table.Column<string>(type: "text", nullable: false),
                    window_ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    site_name = table.Column<string>(type: "text", nullable: false),
                    hours = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    note = table.Column<string>(type: "text", nullable: true),
                    lines = table.Column<string>(type: "jsonb", nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    bound_report_id = table.Column<Guid>(type: "uuid", nullable: true),
                    binding = table.Column<string>(type: "jsonb", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_unlisted_reports", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_unlisted_report_changes_report_id_change_id",
                schema: "work",
                table: "unlisted_report_changes",
                columns: new[] { "report_id", "change_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_unlisted_reports_employee_id_device_id_seq",
                schema: "work",
                table: "unlisted_reports",
                columns: new[] { "employee_id", "device_id", "seq" });

            migrationBuilder.CreateIndex(
                name: "IX_unlisted_reports_submitted_at_id",
                schema: "work",
                table: "unlisted_reports",
                columns: new[] { "submitted_at", "id" },
                filter: "submitted_at IS NOT NULL AND bound_report_id IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "unlisted_report_changes",
                schema: "work");

            migrationBuilder.DropTable(
                name: "unlisted_reports",
                schema: "work");
        }
    }
}
