using BHS.CRG.Application.Backup;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Plan;

namespace BHS.CRG.Api.Modules;

/// <summary>
/// После восстановления копии — проекция типов и перенос прежних правил материалов, как при старте.
///
/// <para>Своя область служб, а не та, в которой шло восстановление: проекция читает типы заново, и
/// контекст, помнящий восстановленное по-своему, был бы ей не помощник.</para>
///
/// <para>При старте расхождение объявления с базой останавливает запуск. Здесь — нет: восстановление
/// уже зафиксировано, и отказ после фиксации отменил бы только сообщение о нём. Расхождение называется
/// в отчёте, а остановит его следующий старт — с тем же текстом.</para>
/// </summary>
public sealed class ModuleTypesRestoreAftercare(IServiceScopeFactory scopes, ILogger<ModuleTypesRestoreAftercare> log)
    : IRestoreAftercare
{
    public async Task RunAsync(List<string> warnings, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            await scope.ServiceProvider.ProjectModuleTypesAsync(ct);
            await scope.ServiceProvider.SeedModulePrintTemplatesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Восстановление: типы или стартовые шаблоны модулей не заведены");
            // Причина — в журнал, а не в отчёт: текст исключения пишет не этот код (правило #1050).
            warnings.Add("Типы и стартовые шаблоны модулей после восстановления не сверены — причина в журнале приложения. " +
                         "Данные восстановлены; до исправления причины API не запустится: при старте эта " +
                         "сверка повторяется.");
            return;
        }

        var services = scope.ServiceProvider;
        var plan = services.GetRequiredService<ModuleRegistry>().Find(PlanModule.ModuleCode);
        if (plan is null) return;
        try
        {
            await plan.InitializeAsync(services, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Восстановление: не перенесены прежние правила материалов ЛСР");
            warnings.Add("Данные восстановлены, но прежние правила материалов ЛСР пока не перенесены. Причина в журнале приложения.");
        }
    }
}
