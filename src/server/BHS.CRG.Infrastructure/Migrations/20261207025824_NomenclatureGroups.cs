using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class NomenclatureGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "nomenclature_group_sets",
                columns: table => new
                {
                    PositionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_nomenclature_group_sets", x => x.PositionId);
                    table.ForeignKey(
                        name: "FK_nomenclature_group_sets_domain_objects_PositionId",
                        column: x => x.PositionId,
                        principalTable: "domain_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "nomenclature_groups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Archived = table.Column<bool>(type: "boolean", nullable: false),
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
                name: "nomenclature_group_memberships",
                columns: table => new
                {
                    PositionId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_nomenclature_group_memberships", x => new { x.PositionId, x.GroupId });
                    table.ForeignKey(
                        name: "FK_nomenclature_group_memberships_domain_objects_PositionId",
                        column: x => x.PositionId,
                        principalTable: "domain_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_nomenclature_group_memberships_nomenclature_group_sets_Posi~",
                        column: x => x.PositionId,
                        principalTable: "nomenclature_group_sets",
                        principalColumn: "PositionId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_nomenclature_group_memberships_nomenclature_groups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "nomenclature_groups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_nomenclature_group_memberships_GroupId_PositionId",
                table: "nomenclature_group_memberships",
                columns: new[] { "GroupId", "PositionId" });

            migrationBuilder.CreateIndex(
                name: "IX_nomenclature_groups_ParentId",
                table: "nomenclature_groups",
                column: "ParentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "nomenclature_group_memberships");

            migrationBuilder.DropTable(
                name: "nomenclature_group_sets");

            migrationBuilder.DropTable(
                name: "nomenclature_groups");
        }
    }
}
