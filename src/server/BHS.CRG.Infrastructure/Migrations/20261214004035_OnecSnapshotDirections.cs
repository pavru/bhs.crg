using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OnecSnapshotDirections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "projects_generation_id",
                table: "onec_nomenclature_sources",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "units_generation_id",
                table: "onec_nomenclature_sources",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "work_types_generation_id",
                table: "onec_nomenclature_sources",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "full_description",
                table: "onec_nomenclature_nodes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "international_abbreviation",
                table: "onec_nomenclature_nodes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "item_type",
                table: "onec_nomenclature_nodes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "visible_in",
                table: "onec_nomenclature_nodes",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "onec_nomenclature_generations",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Legacy");

            migrationBuilder.AddColumn<int>(
                name: "published_scope",
                table: "onec_nomenclature_generations",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "nomenclature_error",
                table: "onec_nomenclature_attempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "project_count",
                table: "onec_nomenclature_attempts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "projects_error",
                table: "onec_nomenclature_attempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "scope",
                table: "onec_nomenclature_attempts",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "units_error",
                table: "onec_nomenclature_attempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "unknown_type_count",
                table: "onec_nomenclature_attempts",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "projects_generation_id",
                table: "onec_nomenclature_sources");

            migrationBuilder.DropColumn(
                name: "units_generation_id",
                table: "onec_nomenclature_sources");

            migrationBuilder.DropColumn(
                name: "work_types_generation_id",
                table: "onec_nomenclature_sources");

            migrationBuilder.DropColumn(
                name: "full_description",
                table: "onec_nomenclature_nodes");

            migrationBuilder.DropColumn(
                name: "international_abbreviation",
                table: "onec_nomenclature_nodes");

            migrationBuilder.DropColumn(
                name: "item_type",
                table: "onec_nomenclature_nodes");

            migrationBuilder.DropColumn(
                name: "visible_in",
                table: "onec_nomenclature_nodes");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "onec_nomenclature_generations");

            migrationBuilder.DropColumn(
                name: "published_scope",
                table: "onec_nomenclature_generations");

            migrationBuilder.DropColumn(
                name: "nomenclature_error",
                table: "onec_nomenclature_attempts");

            migrationBuilder.DropColumn(
                name: "project_count",
                table: "onec_nomenclature_attempts");

            migrationBuilder.DropColumn(
                name: "projects_error",
                table: "onec_nomenclature_attempts");

            migrationBuilder.DropColumn(
                name: "scope",
                table: "onec_nomenclature_attempts");

            migrationBuilder.DropColumn(
                name: "units_error",
                table: "onec_nomenclature_attempts");

            migrationBuilder.DropColumn(
                name: "unknown_type_count",
                table: "onec_nomenclature_attempts");
        }
    }
}
