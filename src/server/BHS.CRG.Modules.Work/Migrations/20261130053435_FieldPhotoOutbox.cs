using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class FieldPhotoOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "field_instance_id",
                schema: "work",
                table: "line_photos",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "field_report_scope_id",
                schema: "work",
                table: "line_photos",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "unlisted_photo_files",
                schema: "work",
                columns: table => new
                {
                    report_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    photo_id = table.Column<Guid>(type: "uuid", nullable: false),
                    blob_path = table.Column<string>(type: "text", nullable: false),
                    preview_blob_path = table.Column<string>(type: "text", nullable: false),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    width = table.Column<int>(type: "integer", nullable: false),
                    height = table.Column<int>(type: "integer", nullable: false),
                    geo_lat = table.Column<double>(type: "double precision", nullable: true),
                    geo_lon = table.Column<double>(type: "double precision", nullable: true),
                    geo_alt = table.Column<double>(type: "double precision", nullable: true),
                    taken_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    stored_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    stored_seq = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_unlisted_photo_files", x => new { x.report_id, x.line_id, x.photo_id });
                    table.ForeignKey(
                        name: "FK_unlisted_photo_files_unlisted_reports_report_id",
                        column: x => x.report_id,
                        principalSchema: "work",
                        principalTable: "unlisted_reports",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "unlisted_photo_files",
                schema: "work");

            migrationBuilder.DropColumn(
                name: "field_instance_id",
                schema: "work",
                table: "line_photos");

            migrationBuilder.DropColumn(
                name: "field_report_scope_id",
                schema: "work",
                table: "line_photos");
        }
    }
}
