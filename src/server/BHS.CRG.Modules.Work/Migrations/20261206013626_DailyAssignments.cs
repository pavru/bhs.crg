using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class DailyAssignments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "daily_assignment_decisions",
                schema: "work",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    employee_id = table.Column<Guid>(type: "uuid", nullable: false),
                    construction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    date = table.Column<DateOnly>(type: "date", nullable: false),
                    schedule_work_id = table.Column<Guid>(type: "uuid", nullable: true),
                    work_type_id = table.Column<Guid>(type: "uuid", nullable: false),
                    section_id = table.Column<Guid>(type: "uuid", nullable: true),
                    unit_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    planned_volume = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    excluded = table.Column<bool>(type: "boolean", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_daily_assignment_decisions", x => x.id);
                    table.CheckConstraint("ck_daily_assignment_planned_volume", "planned_volume IS NULL OR planned_volume > 0");
                });

            migrationBuilder.CreateTable(
                name: "daily_assignment_sources",
                schema: "work",
                columns: table => new
                {
                    construction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    schedule_id = table.Column<Guid>(type: "uuid", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_daily_assignment_sources", x => x.construction_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_daily_assignment_employee_date",
                schema: "work",
                table: "daily_assignment_decisions",
                columns: new[] { "employee_id", "date" });

            migrationBuilder.CreateIndex(
                name: "ix_daily_assignment_site_date",
                schema: "work",
                table: "daily_assignment_decisions",
                columns: new[] { "construction_id", "date" });

            migrationBuilder.CreateIndex(
                name: "ux_daily_assignment_scheduled",
                schema: "work",
                table: "daily_assignment_decisions",
                columns: new[] { "construction_id", "date", "employee_id", "schedule_work_id" },
                unique: true,
                filter: "schedule_work_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "daily_assignment_decisions",
                schema: "work");

            migrationBuilder.DropTable(
                name: "daily_assignment_sources",
                schema: "work");
        }
    }
}
