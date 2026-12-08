using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ManageFieldTypeDefinitions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EditLevel",
                table: "primitive_types",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Open");

            migrationBuilder.AddColumn<bool>(
                name: "IsSystemManaged",
                table: "primitive_types",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Module",
                table: "primitive_types",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "core");

            migrationBuilder.AddColumn<string>(
                name: "EditLevel",
                table: "enum_types",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Open");

            migrationBuilder.AddColumn<bool>(
                name: "IsSystemManaged",
                table: "enum_types",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Module",
                table: "enum_types",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "core");

            migrationBuilder.AddColumn<string[]>(
                name: "ProtectedValueCodes",
                table: "enum_types",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            // Сохраняем ID и JSON со всеми вариантами, включая пользовательские.
            migrationBuilder.Sql("""
                UPDATE enum_types
                SET "EditLevel" = 'Extendable', "IsSystemManaged" = TRUE,
                    "ProtectedValueCodes" = ARRAY['nomenclature', 'work-type']
                WHERE "Id" = '86e53bd7-d606-41f0-bf95-c7cd41d80b0e' AND "Code" = 'classification-tree';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EditLevel",
                table: "primitive_types");

            migrationBuilder.DropColumn(
                name: "IsSystemManaged",
                table: "primitive_types");

            migrationBuilder.DropColumn(
                name: "Module",
                table: "primitive_types");

            migrationBuilder.DropColumn(
                name: "EditLevel",
                table: "enum_types");

            migrationBuilder.DropColumn(
                name: "IsSystemManaged",
                table: "enum_types");

            migrationBuilder.DropColumn(
                name: "Module",
                table: "enum_types");

            migrationBuilder.DropColumn(
                name: "ProtectedValueCodes",
                table: "enum_types");
        }
    }
}
