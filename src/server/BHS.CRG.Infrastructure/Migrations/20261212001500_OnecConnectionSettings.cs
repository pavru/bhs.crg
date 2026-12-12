using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OnecConnectionSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "allow_local_http",
                table: "onec_nomenclature_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "base_url",
                table: "onec_nomenclature_settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "managed",
                table: "onec_nomenclature_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "protected_password",
                table: "onec_nomenclature_settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "username",
                table: "onec_nomenclature_settings",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "allow_local_http",
                table: "onec_nomenclature_settings");

            migrationBuilder.DropColumn(
                name: "base_url",
                table: "onec_nomenclature_settings");

            migrationBuilder.DropColumn(
                name: "managed",
                table: "onec_nomenclature_settings");

            migrationBuilder.DropColumn(
                name: "protected_password",
                table: "onec_nomenclature_settings");

            migrationBuilder.DropColumn(
                name: "username",
                table: "onec_nomenclature_settings");
        }
    }
}
