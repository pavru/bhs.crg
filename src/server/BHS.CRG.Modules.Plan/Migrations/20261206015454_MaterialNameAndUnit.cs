using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Plan.Migrations
{
    /// <inheritdoc />
    public partial class MaterialNameAndUnit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "legacy_status",
                schema: "plan",
                table: "resource_matches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source_unit",
                schema: "plan",
                table: "resource_matches",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM plan.resource_matches WHERE kind = 'NameAndUnit'");

            migrationBuilder.DropColumn(
                name: "legacy_status",
                schema: "plan",
                table: "resource_matches");

            migrationBuilder.DropColumn(
                name: "source_unit",
                schema: "plan",
                table: "resource_matches");
        }
    }
}
