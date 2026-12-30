using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Modules;

/// <summary>
/// После восстановления копии — проекция типов и обработка восстановленных данных модулей.
///
/// <para>Своя область служб, а не та, в которой шло восстановление: проекция читает типы заново, и
/// контекст, помнящий восстановленное по-своему, был бы ей не помощник.</para>
///
/// <para>При старте расхождение объявления с базой останавливает запуск. Здесь — нет: восстановление
/// уже зафиксировано, и отказ после фиксации отменил бы только сообщение о нём. Расхождение называется
/// в отчёте, а остановит его следующий старт — с тем же текстом.</para>
/// </summary>
public sealed class ModuleTypesRestoreAftercare(IServiceScopeFactory scopes, ModuleRegistry modules, TagCatalog tags,
    ILogger<ModuleTypesRestoreAftercare> log, bool restoreCatalogDefinitions = false)
    : IRestoreAftercare
{
    public bool RestoreCatalogDefinitions => restoreCatalogDefinitions;

    public IReadOnlyList<ModuleTypeSpec> ProjectedModuleTypes =>
        ModuleTypeProjector.ModuleTypes(modules.Enabled.Concat(modules.Disabled));

    public IReadOnlyList<(string Code, string Reason)> PreviousCatalogRollbackConflicts(IReadOnlyList<DocumentType> types) =>
        ModuleTypeProjectionHandler.PreviousCatalogConflicts(
            ModuleTypeProjector.PreviousCatalogSpecs(modules), types, tags, beforeUpdate: types);

    public async Task RunAsync(List<string> warnings, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            if (RestoreCatalogDefinitions) await scope.ServiceProvider.ProjectCatalogsAsync(warnings, ct);
            else await scope.ServiceProvider.ProjectModuleTypesAsync(ct);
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
        foreach (var module in services.GetRequiredService<ModuleRegistry>().Enabled)
        {
            if (module.Schema?.AfterRestoreAsync is not { } afterRestore) continue;
            try
            {
                await afterRestore(services, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Восстановление: не обработаны данные модуля {Module}", module.Code);
                warnings.Add($"Данные модуля «{module.Title}» восстановлены, но не приведены к действующему формату. " +
                             "Причина в журнале приложения.");
            }
        }
    }
}
