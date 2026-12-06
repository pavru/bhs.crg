using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class DailyAssignmentReferenceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_daily_assignment_section",
                schema: "work",
                table: "daily_assignment_decisions",
                column: "section_id");

            migrationBuilder.CreateIndex(
                name: "ix_daily_assignment_unit",
                schema: "work",
                table: "daily_assignment_decisions",
                column: "unit_id");

            migrationBuilder.CreateIndex(
                name: "ix_daily_assignment_work_type",
                schema: "work",
                table: "daily_assignment_decisions",
                column: "work_type_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_daily_assignment_section",
                schema: "work",
                table: "daily_assignment_decisions");

            migrationBuilder.DropIndex(
                name: "ix_daily_assignment_unit",
                schema: "work",
                table: "daily_assignment_decisions");

            migrationBuilder.DropIndex(
                name: "ix_daily_assignment_work_type",
                schema: "work",
                table: "daily_assignment_decisions");
        }
    }
}
