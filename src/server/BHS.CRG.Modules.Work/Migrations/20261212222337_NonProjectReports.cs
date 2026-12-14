using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class NonProjectReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_report_lines_reports_report_id",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropIndex(
                name: "ux_reports_key",
                schema: "work",
                table: "reports");

            migrationBuilder.AlterColumn<Guid>(
                name: "construction_id",
                schema: "work",
                table: "reports",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<bool>(
                name: "is_non_project",
                schema: "work",
                table: "reports",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<Guid>(
                name: "work_type_id",
                schema: "work",
                table: "report_lines",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<Guid>(
                name: "work_plan_item_id",
                schema: "work",
                table: "report_lines",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<decimal>(
                name: "volume",
                schema: "work",
                table: "report_lines",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,4)",
                oldPrecision: 18,
                oldScale: 4);

            migrationBuilder.AlterColumn<Guid>(
                name: "unit_id",
                schema: "work",
                table: "report_lines",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<bool>(
                name: "is_non_project",
                schema: "work",
                table: "report_lines",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "work_description",
                schema: "work",
                table: "report_lines",
                type: "text",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "construction_id",
                schema: "work",
                table: "report_changes",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<Guid>(
                name: "work_type_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<Guid>(
                name: "unit_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<Guid>(
                name: "construction_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<bool>(
                name: "is_non_project",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "issued_by_user_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "replaced_by_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_reports_id_is_non_project",
                schema: "work",
                table: "reports",
                columns: new[] { "id", "is_non_project" });

            migrationBuilder.CreateIndex(
                name: "ux_reports_key",
                schema: "work",
                table: "reports",
                columns: new[] { "employee_id", "construction_id", "date", "shift" },
                unique: true,
                filter: "NOT is_non_project");

            migrationBuilder.CreateIndex(
                name: "ux_reports_non_project_key",
                schema: "work",
                table: "reports",
                columns: new[] { "employee_id", "date", "shift" },
                unique: true,
                filter: "is_non_project");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reports_scope",
                schema: "work",
                table: "reports",
                sql: "(is_non_project AND construction_id IS NULL AND NOT has_extra_assignment_scope) OR (NOT is_non_project AND construction_id IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_report_lines_report_id_is_non_project",
                schema: "work",
                table: "report_lines",
                columns: new[] { "report_id", "is_non_project" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_report_lines_scope",
                schema: "work",
                table: "report_lines",
                sql: "(NOT is_non_project AND work_type_id IS NOT NULL AND unit_id IS NOT NULL AND volume IS NOT NULL AND work_plan_item_id IS NOT NULL AND work_description IS NULL) OR (is_non_project AND work_plan_item_id IS NULL AND section_id IS NULL AND variant_id IS NULL AND NOT is_crew AND ((work_type_id IS NOT NULL AND unit_id IS NOT NULL AND work_description IS NULL AND (volume IS NULL OR volume > 0)) OR (work_type_id IS NULL AND unit_id IS NULL AND volume IS NULL AND work_description IS NOT NULL AND btrim(work_description) <> '')))");

            migrationBuilder.AddCheckConstraint(
                name: "ck_daily_assignment_scope",
                schema: "work",
                table: "daily_assignment_decisions",
                sql: "(NOT is_non_project AND construction_id IS NOT NULL AND issued_by_user_id IS NULL AND work_type_id IS NOT NULL AND unit_id IS NOT NULL) OR (is_non_project AND construction_id IS NULL AND issued_by_user_id IS NOT NULL AND schedule_work_id IS NULL AND section_id IS NULL AND NOT is_extra AND planned_volume IS NULL AND ((work_type_id IS NOT NULL AND unit_id IS NOT NULL) OR (work_type_id IS NULL AND unit_id IS NULL AND btrim(name) <> '')))");

            migrationBuilder.AddForeignKey(
                name: "FK_report_lines_reports_report_id_is_non_project",
                schema: "work",
                table: "report_lines",
                columns: new[] { "report_id", "is_non_project" },
                principalSchema: "work",
                principalTable: "reports",
                principalColumns: new[] { "id", "is_non_project" },
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM work.reports WHERE is_non_project)
                        OR EXISTS (SELECT 1 FROM work.daily_assignment_decisions WHERE is_non_project)
                        OR EXISTS (SELECT 1 FROM work.report_changes WHERE construction_id IS NULL) THEN
                        RAISE EXCEPTION 'Cannot remove non-project report support while its records exist';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "replaced_by_id",
                schema: "work",
                table: "daily_assignment_decisions");

            migrationBuilder.DropForeignKey(
                name: "FK_report_lines_reports_report_id_is_non_project",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_reports_id_is_non_project",
                schema: "work",
                table: "reports");

            migrationBuilder.DropIndex(
                name: "ux_reports_key",
                schema: "work",
                table: "reports");

            migrationBuilder.DropIndex(
                name: "ux_reports_non_project_key",
                schema: "work",
                table: "reports");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reports_scope",
                schema: "work",
                table: "reports");

            migrationBuilder.DropIndex(
                name: "IX_report_lines_report_id_is_non_project",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropCheckConstraint(
                name: "ck_report_lines_scope",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropCheckConstraint(
                name: "ck_daily_assignment_scope",
                schema: "work",
                table: "daily_assignment_decisions");

            migrationBuilder.DropColumn(
                name: "is_non_project",
                schema: "work",
                table: "reports");

            migrationBuilder.DropColumn(
                name: "is_non_project",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropColumn(
                name: "work_description",
                schema: "work",
                table: "report_lines");

            migrationBuilder.DropColumn(
                name: "is_non_project",
                schema: "work",
                table: "daily_assignment_decisions");

            migrationBuilder.DropColumn(
                name: "issued_by_user_id",
                schema: "work",
                table: "daily_assignment_decisions");

            migrationBuilder.AlterColumn<Guid>(
                name: "construction_id",
                schema: "work",
                table: "reports",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "work_type_id",
                schema: "work",
                table: "report_lines",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "work_plan_item_id",
                schema: "work",
                table: "report_lines",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "volume",
                schema: "work",
                table: "report_lines",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,4)",
                oldPrecision: 18,
                oldScale: 4,
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "unit_id",
                schema: "work",
                table: "report_lines",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "construction_id",
                schema: "work",
                table: "report_changes",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "work_type_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "unit_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "construction_id",
                schema: "work",
                table: "daily_assignment_decisions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "ux_reports_key",
                schema: "work",
                table: "reports",
                columns: new[] { "employee_id", "construction_id", "date", "shift" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_report_lines_reports_report_id",
                schema: "work",
                table: "report_lines",
                column: "report_id",
                principalSchema: "work",
                principalTable: "reports",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
