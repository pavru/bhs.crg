using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class WorkTypeGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "work_type_group_sets",
                columns: table => new
                {
                    WorkTypeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_work_type_group_sets", x => x.WorkTypeId);
                    table.ForeignKey(
                        name: "FK_work_type_group_sets_domain_objects_WorkTypeId",
                        column: x => x.WorkTypeId,
                        principalTable: "domain_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "work_type_groups",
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
                    table.PrimaryKey("PK_work_type_groups", x => x.Id);
                    table.CheckConstraint("CK_work_type_groups_parent", "\"ParentId\" <> \"Id\"");
                    table.ForeignKey(
                        name: "FK_work_type_groups_work_type_groups_ParentId",
                        column: x => x.ParentId,
                        principalTable: "work_type_groups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "work_type_group_memberships",
                columns: table => new
                {
                    WorkTypeId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_work_type_group_memberships", x => new { x.WorkTypeId, x.GroupId });
                    table.ForeignKey(
                        name: "FK_work_type_group_memberships_work_type_group_sets_WorkTypeId",
                        column: x => x.WorkTypeId,
                        principalTable: "work_type_group_sets",
                        principalColumn: "WorkTypeId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_work_type_group_memberships_work_type_groups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "work_type_groups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_work_type_group_memberships_GroupId",
                table: "work_type_group_memberships",
                column: "GroupId");

            migrationBuilder.CreateIndex(
                name: "IX_work_type_groups_ParentId",
                table: "work_type_groups",
                column: "ParentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "work_type_group_memberships");

            migrationBuilder.DropTable(
                name: "work_type_group_sets");

            migrationBuilder.DropTable(
                name: "work_type_groups");
        }
    }
}
