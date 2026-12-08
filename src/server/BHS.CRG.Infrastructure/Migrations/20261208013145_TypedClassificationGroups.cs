using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TypedClassificationGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Сбрасывается только прежняя тестовая классификация. Таблицы карточек и их связей не трогаем.
            migrationBuilder.Sql("""
                DELETE FROM nomenclature_group_memberships;
                DELETE FROM work_type_group_memberships;
                DELETE FROM nomenclature_group_sets;
                DELETE FROM work_type_group_sets;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_nomenclature_group_memberships_nomenclature_groups_GroupId",
                table: "nomenclature_group_memberships");

            migrationBuilder.DropForeignKey(
                name: "FK_work_type_group_memberships_work_type_groups_GroupId",
                table: "work_type_group_memberships");

            migrationBuilder.DropTable(
                name: "nomenclature_groups");

            migrationBuilder.DropTable(
                name: "work_type_groups");

            migrationBuilder.AddForeignKey(
                name: "FK_nomenclature_group_memberships_domain_objects_GroupId",
                table: "nomenclature_group_memberships",
                column: "GroupId",
                principalTable: "domain_objects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_work_type_group_memberships_domain_objects_GroupId",
                table: "work_type_group_memberships",
                column: "GroupId",
                principalTable: "domain_objects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM domain_objects WHERE "CompositeTypeId" = 'ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9')
                        OR EXISTS (SELECT 1 FROM nomenclature_group_sets)
                        OR EXISTS (SELECT 1 FROM work_type_group_sets)
                    THEN
                        RAISE EXCEPTION 'Обратная миграция заполненной типизированной классификации невозможна.';
                    END IF;
                END
                $rollback$;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_nomenclature_group_memberships_domain_objects_GroupId",
                table: "nomenclature_group_memberships");

            migrationBuilder.DropForeignKey(
                name: "FK_work_type_group_memberships_domain_objects_GroupId",
                table: "work_type_group_memberships");

            migrationBuilder.CreateTable(
                name: "nomenclature_groups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Archived = table.Column<bool>(type: "boolean", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_nomenclature_groups", x => x.Id);
                    table.CheckConstraint("CK_nomenclature_groups_parent", "\"ParentId\" <> \"Id\"");
                    table.ForeignKey(
                        name: "FK_nomenclature_groups_nomenclature_groups_ParentId",
                        column: x => x.ParentId,
                        principalTable: "nomenclature_groups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "work_type_groups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Archived = table.Column<bool>(type: "boolean", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_work_type_groups", x => x.Id);
                    table.CheckConstraint("CK_work_type_groups_parent", "\"ParentId\" <> \"Id\"");
                    table.ForeignKey(
                        name: "FK_work_type_groups_work_type_groups_ParentId",
                        column: x => x.ParentId,
                        principalTable: "work_type_groups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_nomenclature_groups_ParentId",
                table: "nomenclature_groups",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_work_type_groups_ParentId",
                table: "work_type_groups",
                column: "ParentId");

            migrationBuilder.AddForeignKey(
                name: "FK_nomenclature_group_memberships_nomenclature_groups_GroupId",
                table: "nomenclature_group_memberships",
                column: "GroupId",
                principalTable: "nomenclature_groups",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_work_type_group_memberships_work_type_groups_GroupId",
                table: "work_type_group_memberships",
                column: "GroupId",
                principalTable: "work_type_groups",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
