using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class DeviceInstanceIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "InstanceId",
                schema: "work",
                table: "device_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "InstanceId",
                schema: "work",
                table: "device_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE work.device_invitations SET "InstanceId" = '00000000-0000-0000-0000-000000000000';
                UPDATE work.device_sessions SET "InstanceId" = '00000000-0000-0000-0000-000000000000';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InstanceId",
                schema: "work",
                table: "device_sessions");

            migrationBuilder.DropColumn(
                name: "InstanceId",
                schema: "work",
                table: "device_invitations");
        }
    }
}
