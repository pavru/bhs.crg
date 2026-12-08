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
            // Коллизии определения обнаруживаются до изменения данных и схемы прежних деревьев.
            migrationBuilder.Sql("""
                DO $preflight$
                DECLARE
                    conflicting_code text;
                BEGIN
                    SELECT "Code" INTO conflicting_code FROM document_types
                    WHERE ("Id" <> 'ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9'
                        AND (lower(regexp_replace("Name" COLLATE pg_catalog.pg_unicode_fast, '^[[:space:]]+|[[:space:]]+$', '', 'g')) = 'группа'
                            OR lower(btrim("Code") COLLATE pg_catalog.pg_unicode_fast) = 'группаклассификации'))
                        OR ("Id" = 'ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9'
                            AND ("Code" <> 'ГруппаКлассификации' OR "Name" <> 'Группа' OR "Module" <> 'core'))
                    LIMIT 1;
                    IF FOUND THEN
                        RAISE EXCEPTION 'Переход на типизированные группы: тип с кодом «%» конфликтует с системным типом «Группа» (ГруппаКлассификации).', conflicting_code
                            USING HINT = 'Устраните коллизию в прежней версии приложения перед обновлением.';
                    END IF;

                    SELECT "Code" INTO conflicting_code FROM enum_types
                    WHERE ("Id" <> '86e53bd7-d606-41f0-bf95-c7cd41d80b0e'
                        AND lower(btrim("Code") COLLATE pg_catalog.pg_unicode_fast) = 'classification-tree')
                        OR ("Id" = '86e53bd7-d606-41f0-bf95-c7cd41d80b0e'
                            AND ("Code" <> 'classification-tree' OR "Name" <> 'Дерево групп'
                                OR "Description" IS NOT NULL OR "Group" IS NOT NULL))
                    LIMIT 1;
                    IF FOUND THEN
                        RAISE EXCEPTION 'Переход на типизированные группы: перечисление с кодом «%» конфликтует с системным перечислением «Дерево групп» (classification-tree).', conflicting_code
                            USING HINT = 'Устраните коллизию в прежней версии приложения перед обновлением.';
                    END IF;
                END
                $preflight$;
                """);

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
