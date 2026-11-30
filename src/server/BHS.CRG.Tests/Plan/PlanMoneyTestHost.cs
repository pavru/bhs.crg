using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Tests.Integration;

namespace BHS.CRG.Tests.Plan;

// Кандидаты наборов берут примеры со всех строек. Другие тесты могут использовать те же числа.
public sealed class PlanMoneyTestHost : ModuleOnlyHost
{
    protected override string ModuleCode => PlanModule.ModuleCode;
    protected override string DatabaseSuffix => "plan_money";
    protected override IReadOnlyList<string> SchemasDroppedBeforeStart => ["public", PlanDbContext.SchemaName];
}
