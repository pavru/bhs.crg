using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Plan.Migrations
{
    /// <inheritdoc />
    public partial class EstimateWorkAssignments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE plan.estimates ALTER CONSTRAINT fk_estimates_current_revision DEFERRABLE INITIALLY IMMEDIATE;
                """);

            migrationBuilder.DropIndex(
                name: "IX_schedule_works_schedule_id_source_row_id_section_id",
                schema: "plan",
                table: "schedule_works");

            migrationBuilder.AddColumn<Guid>(
                name: "source_assignment_id",
                schema: "plan",
                table: "schedule_works",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "estimate_work_assignments",
                schema: "plan",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    row_id = table.Column<Guid>(type: "uuid", nullable: false),
                    work_type_id = table.Column<Guid>(type: "uuid", nullable: false),
                    unit_id = table.Column<Guid>(type: "uuid", nullable: false),
                    plan_item_id = table.Column<Guid>(type: "uuid", nullable: true),
                    is_primary = table.Column<bool>(type: "boolean", nullable: false),
                    mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    factor = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: true),
                    volume = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_estimate_work_assignments", x => x.id);
                    table.CheckConstraint("ck_estimate_work_assignments_volume_mode", "(mode = 'Factor' AND factor IS NOT NULL AND factor > 0) OR (mode = 'Explicit' AND factor IS NULL AND (volume IS NULL OR volume >= 0))");
                    table.ForeignKey(
                        name: "FK_estimate_work_assignments_estimate_rows_row_id",
                        column: x => x.row_id,
                        principalSchema: "plan",
                        principalTable: "estimate_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("""
                INSERT INTO plan.estimate_work_assignments
                    (id, row_id, work_type_id, unit_id, plan_item_id, is_primary, mode, factor, volume)
                SELECT id, id, work_type_id, unit_id, plan_item_id, TRUE, 'Factor', factor, volume
                FROM plan.estimate_rows
                WHERE kind = 'Work' AND work_type_id IS NOT NULL AND unit_id IS NOT NULL
                    AND plan_item_id IS NOT NULL AND factor > 0;

                UPDATE plan.schedule_works AS work
                SET source_assignment_id = assignment.id
                FROM plan.estimate_work_assignments AS assignment
                WHERE assignment.row_id = work.source_row_id;

                CREATE FUNCTION plan.check_estimate_assignment_primary() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    owner_id uuid := COALESCE(NEW.row_id, OLD.row_id);
                    total integer;
                    primary_count integer;
                BEGIN
                    SELECT count(*), count(*) FILTER (WHERE is_primary) INTO total, primary_count
                    FROM plan.estimate_work_assignments WHERE row_id = owner_id;
                    IF total > 0 AND primary_count <> 1 THEN
                        RAISE EXCEPTION 'В непустом наборе назначений должен быть ровно один основной вид.'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_estimate_assignment_primary';
                    END IF;
                    RETURN NULL;
                END
                $$;

                CREATE CONSTRAINT TRIGGER estimate_assignment_primary
                    AFTER INSERT OR UPDATE OR DELETE ON plan.estimate_work_assignments
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    EXECUTE FUNCTION plan.check_estimate_assignment_primary();
                """);

            migrationBuilder.CreateIndex(
                name: "IX_schedule_works_schedule_id_source_assignment_id_section_id",
                schema: "plan",
                table: "schedule_works",
                columns: new[] { "schedule_id", "source_assignment_id", "section_id" },
                unique: true,
                filter: "source_assignment_id IS NOT NULL")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_schedule_works_schedule_id_source_row_id_section_id",
                schema: "plan",
                table: "schedule_works",
                columns: new[] { "schedule_id", "source_row_id", "section_id" },
                unique: true,
                filter: "source_row_id IS NOT NULL AND source_assignment_id IS NULL")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_schedule_works_source_assignment_id",
                schema: "plan",
                table: "schedule_works",
                column: "source_assignment_id");

            migrationBuilder.CreateIndex(
                name: "IX_estimate_work_assignments_plan_item_id",
                schema: "plan",
                table: "estimate_work_assignments",
                column: "plan_item_id");

            migrationBuilder.CreateIndex(
                name: "IX_estimate_work_assignments_row_id_work_type_id",
                schema: "plan",
                table: "estimate_work_assignments",
                columns: new[] { "row_id", "work_type_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_estimate_work_assignments_unit_id",
                schema: "plan",
                table: "estimate_work_assignments",
                column: "unit_id");

            migrationBuilder.CreateIndex(
                name: "IX_estimate_work_assignments_work_type_id",
                schema: "plan",
                table: "estimate_work_assignments",
                column: "work_type_id");

            migrationBuilder.AddForeignKey(
                name: "FK_schedule_works_estimate_work_assignments_source_assignment_~",
                schema: "plan",
                table: "schedule_works",
                column: "source_assignment_id",
                principalSchema: "plan",
                principalTable: "estimate_work_assignments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM plan.estimate_work_assignments WHERE mode = 'Explicit' OR NOT is_primary) THEN
                        RAISE EXCEPTION 'Схема до разноски не поддерживает сохранённые явные объёмы и дополнительные назначения.';
                    END IF;
                END
                $$;
                """);
            migrationBuilder.Sql("""
                ALTER TABLE plan.estimates ALTER CONSTRAINT fk_estimates_current_revision NOT DEFERRABLE;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_schedule_works_estimate_work_assignments_source_assignment_~",
                schema: "plan",
                table: "schedule_works");

            migrationBuilder.DropTable(
                name: "estimate_work_assignments",
                schema: "plan");
            migrationBuilder.Sql("DROP FUNCTION plan.check_estimate_assignment_primary();");

            migrationBuilder.DropIndex(
                name: "IX_schedule_works_schedule_id_source_assignment_id_section_id",
                schema: "plan",
                table: "schedule_works");

            migrationBuilder.DropIndex(
                name: "IX_schedule_works_schedule_id_source_row_id_section_id",
                schema: "plan",
                table: "schedule_works");

            migrationBuilder.DropIndex(
                name: "IX_schedule_works_source_assignment_id",
                schema: "plan",
                table: "schedule_works");

            migrationBuilder.DropColumn(
                name: "source_assignment_id",
                schema: "plan",
                table: "schedule_works");

            migrationBuilder.CreateIndex(
                name: "IX_schedule_works_schedule_id_source_row_id_section_id",
                schema: "plan",
                table: "schedule_works",
                columns: new[] { "schedule_id", "source_row_id", "section_id" },
                unique: true,
                filter: "source_row_id IS NOT NULL")
                .Annotation("Npgsql:NullsDistinct", false);
        }
    }
}
