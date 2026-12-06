using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class DailyAssignmentReportLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "daily_assignment_id",
                schema: "work",
                table: "report_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "daily_assignment_credits",
                schema: "work",
                columns: table => new
                {
                    line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    schedule_work_id = table.Column<Guid>(type: "uuid", nullable: false),
                    work_type_id = table.Column<Guid>(type: "uuid", nullable: false),
                    section_id = table.Column<Guid>(type: "uuid", nullable: true),
                    unit_id = table.Column<Guid>(type: "uuid", nullable: false),
                    credited_by = table.Column<Guid>(type: "uuid", nullable: false),
                    credited_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_daily_assignment_credits", x => x.line_id);
                    table.ForeignKey(
                        name: "FK_daily_assignment_credits_report_lines_line_id",
                        column: x => x.line_id,
                        principalSchema: "work",
                        principalTable: "report_lines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ux_report_lines_daily_assignment",
                schema: "work",
                table: "report_lines",
                columns: new[] { "daily_assignment_id", "report_id" },
                unique: true,
                filter: "daily_assignment_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_daily_assignment_credit_work",
                schema: "work",
                table: "daily_assignment_credits",
                column: "schedule_work_id");

            migrationBuilder.AddForeignKey(
                name: "FK_report_lines_daily_assignment_decisions_daily_assignment_id",
                schema: "work",
                table: "report_lines",
                column: "daily_assignment_id",
                principalSchema: "work",
                principalTable: "daily_assignment_decisions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_report_lines_daily_assignment_decisions_daily_assignment_id",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropTable(
                name: "daily_assignment_credits",
                schema: "work");

            migrationBuilder.DropIndex(
                name: "ux_report_lines_daily_assignment",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropColumn(
                name: "daily_assignment_id",
                schema: "work",
                table: "report_lines");
        }
    }
}
