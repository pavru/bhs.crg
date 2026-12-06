using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OnecNomenclatureMatching : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "onec_nomenclature_matches",
                columns: table => new
                {
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ref_key = table.Column<Guid>(type: "uuid", nullable: false),
                    local_position_id = table.Column<Guid>(type: "uuid", nullable: true),
                    revision = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_by = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_onec_nomenclature_matches", x => new { x.source_id, x.kind, x.ref_key });
                    table.CheckConstraint("ck_onec_nomenclature_matches_kind", "kind = 'Nomenclature'");
                    table.ForeignKey(
                        name: "FK_onec_nomenclature_matches_onec_nomenclature_sources_source_~",
                        column: x => x.source_id,
                        principalTable: "onec_nomenclature_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_onec_nomenclature_matches_target",
                        column: x => x.local_position_id,
                        principalTable: "domain_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_onec_nomenclature_matches_local_position_id",
                table: "onec_nomenclature_matches",
                column: "local_position_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "onec_nomenclature_matches");
        }
    }
}
