using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Modules.Work.Migrations;

[DbContext(typeof(WorkDbContext))]
[Migration("20261130011000_PreserveWorkDeviceClosuresDuringRestore")]
public sealed class PreserveWorkDeviceClosuresDuringRestore : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- Импорт накладывает снимок на живые строки. Окончательное закрытие и
        -- погашение приглашения нельзя отменять более ранним снимком.
        CREATE FUNCTION work.keep_terminal_device_row_on_restore() RETURNS trigger
        LANGUAGE plpgsql AS $body$
        BEGIN
            RETURN OLD;
        END;
        $body$;

        CREATE TRIGGER keep_closed_device_session_on_restore
        BEFORE UPDATE ON work.device_sessions
        FOR EACH ROW WHEN (
            current_setting('bhs.module_restore', true) = 'on'
            AND (OLD."ReplacedById" IS NOT NULL OR OLD."ClosedByDismissal" IS TRUE
                OR OLD."Revocation" IN ('Dismissal', 'Lost')))
        EXECUTE FUNCTION work.keep_terminal_device_row_on_restore();

        CREATE TRIGGER keep_redeemed_replacement_on_restore
        BEFORE UPDATE ON work.device_invitations
        FOR EACH ROW WHEN (
            current_setting('bhs.module_restore', true) = 'on'
            AND OLD."ReplacesDeviceId" IS NOT NULL AND OLD."RedeemedAt" IS NOT NULL)
        EXECUTE FUNCTION work.keep_terminal_device_row_on_restore();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER keep_redeemed_replacement_on_restore ON work.device_invitations;
        DROP TRIGGER keep_closed_device_session_on_restore ON work.device_sessions;
        DROP FUNCTION work.keep_terminal_device_row_on_restore();
        """);
}
