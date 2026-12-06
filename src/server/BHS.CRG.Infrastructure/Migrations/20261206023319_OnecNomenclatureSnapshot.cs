using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OnecNomenclatureSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "onec_nomenclature_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: true),
                    profile = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    version = table.Column<Guid>(type: "uuid", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_onec_nomenclature_settings", x => x.id);
                    table.CheckConstraint("ck_onec_setting_active", "NOT enabled OR (source_id IS NOT NULL AND profile IS NOT NULL AND fingerprint IS NOT NULL)");
                    table.CheckConstraint("ck_onec_setting_slot", "id = 1");
                });

            migrationBuilder.CreateTable(
                name: "onec_nomenclature_sources",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    profile = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    current_generation_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_onec_nomenclature_sources", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "onec_nomenclature_attempts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    settings_version = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    nomenclature_count = table.Column<int>(type: "integer", nullable: true),
                    category_count = table.Column<int>(type: "integer", nullable: true),
                    unit_count = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_onec_nomenclature_attempts", x => x.id);
                    table.ForeignKey(
                        name: "FK_onec_nomenclature_attempts_onec_nomenclature_sources_source~",
                        column: x => x.source_id,
                        principalTable: "onec_nomenclature_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "onec_nomenclature_generations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_onec_nomenclature_generations", x => x.id);
                    table.ForeignKey(
                        name: "FK_onec_nomenclature_generations_onec_nomenclature_sources_sou~",
                        column: x => x.source_id,
                        principalTable: "onec_nomenclature_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "onec_nomenclature_nodes",
                columns: table => new
                {
                    generation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ref_key = table.Column<Guid>(type: "uuid", nullable: false),
                    parent_key = table.Column<Guid>(type: "uuid", nullable: true),
                    unit_key = table.Column<Guid>(type: "uuid", nullable: true),
                    category_key = table.Column<Guid>(type: "uuid", nullable: true),
                    code = table.Column<string>(type: "text", nullable: true),
                    description = table.Column<string>(type: "text", nullable: true),
                    article = table.Column<string>(type: "text", nullable: true),
                    data_version = table.Column<string>(type: "text", nullable: true),
                    is_folder = table.Column<bool>(type: "boolean", nullable: false),
                    deletion_mark = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_onec_nomenclature_nodes", x => new { x.generation_id, x.kind, x.ref_key });
                    table.ForeignKey(
                        name: "FK_onec_nomenclature_nodes_onec_nomenclature_generations_gener~",
                        column: x => x.generation_id,
                        principalTable: "onec_nomenclature_generations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "onec_nomenclature_settings",
                columns: new[] { "id", "enabled", "fingerprint", "profile", "source_id", "version" },
                values: new object[] { 1, false, null, null, null, new Guid("9a402bd3-8839-4599-94bc-261d4f383960") });

            migrationBuilder.CreateIndex(
                name: "IX_onec_nomenclature_attempts_job_id",
                table: "onec_nomenclature_attempts",
                column: "job_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_onec_nomenclature_attempts_source_id_created_at_id",
                table: "onec_nomenclature_attempts",
                columns: new[] { "source_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_onec_nomenclature_generations_source_id",
                table: "onec_nomenclature_generations",
                column: "source_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "onec_nomenclature_attempts");

            migrationBuilder.DropTable(
                name: "onec_nomenclature_nodes");

            migrationBuilder.DropTable(
                name: "onec_nomenclature_settings");

            migrationBuilder.DropTable(
                name: "onec_nomenclature_generations");

            migrationBuilder.DropTable(
                name: "onec_nomenclature_sources");
        }
    }
}
