using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BHS.CRG.Modules.Work.Migrations
{
    /// <inheritdoc />
    public partial class WorkDeviceReplacement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "report_scope_id",
                schema: "work",
                table: "unlisted_reports",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "scope_instance_id",
                schema: "work",
                table: "unlisted_reports",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ClosedByDismissal",
                schema: "work",
                table: "device_sessions",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplacedById",
                schema: "work",
                table: "device_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReportScopeId",
                schema: "work",
                table: "device_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ChangeId",
                schema: "work",
                table: "device_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedInvitationCode",
                schema: "work",
                table: "device_invitations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplacementAuthorId",
                schema: "work",
                table: "device_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplacementAuthorName",
                schema: "work",
                table: "device_invitations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReplacementJournaledAt",
                schema: "work",
                table: "device_invitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplacementReason",
                schema: "work",
                table: "device_invitations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplacementRequestHash",
                schema: "work",
                table: "device_invitations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplacesDeviceId",
                schema: "work",
                table: "device_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE work.device_sessions SET "ClosedByDismissal" = true WHERE "Revocation" = 'Dismissal';
                """);

            migrationBuilder.CreateIndex(
                name: "IX_unlisted_reports_employee_id_scope_instance_id_report_scope~",
                schema: "work",
                table: "unlisted_reports",
                columns: new[] { "employee_id", "scope_instance_id", "report_scope_id", "seq" });

            migrationBuilder.CreateIndex(
                name: "IX_device_invitations_ReplacesDeviceId_ChangeId",
                schema: "work",
                table: "device_invitations",
                columns: new[] { "ReplacesDeviceId", "ChangeId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_unlisted_reports_employee_id_scope_instance_id_report_scope~",
                schema: "work",
                table: "unlisted_reports");

            migrationBuilder.DropIndex(
                name: "IX_device_invitations_ReplacesDeviceId_ChangeId",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "report_scope_id",
                schema: "work",
                table: "unlisted_reports");

            migrationBuilder.DropColumn(
                name: "scope_instance_id",
                schema: "work",
                table: "unlisted_reports");

            migrationBuilder.DropColumn(
                name: "ClosedByDismissal",
                schema: "work",
                table: "device_sessions");

            migrationBuilder.DropColumn(
                name: "ReplacedById",
                schema: "work",
                table: "device_sessions");

            migrationBuilder.DropColumn(
                name: "ReportScopeId",
                schema: "work",
                table: "device_sessions");

            migrationBuilder.DropColumn(
                name: "ChangeId",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "ProtectedInvitationCode",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "ReplacementAuthorId",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "ReplacementAuthorName",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "ReplacementJournaledAt",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "ReplacementReason",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "ReplacementRequestHash",
                schema: "work",
                table: "device_invitations");

            migrationBuilder.DropColumn(
                name: "ReplacesDeviceId",
                schema: "work",
                table: "device_invitations");
        }
    }
}
