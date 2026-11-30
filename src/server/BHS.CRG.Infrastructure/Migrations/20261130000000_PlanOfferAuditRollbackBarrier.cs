using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261130000000_PlanOfferAuditRollbackBarrier")]
public sealed class PlanOfferAuditRollbackBarrier : Migration
{
    // update.sh проверяет журнал EF перед возвратом к прежнему API, который ещё пишет суммы.
    protected override void Up(MigrationBuilder migrationBuilder) { }

    protected override void Down(MigrationBuilder migrationBuilder) { }
}
