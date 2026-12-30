using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Modules;

public static partial class ModuleTypeProjector
{
    /// <summary>Проецирует справочники с зависимыми типами и проверяет совместимость с 3.6.16 перед фиксацией.</summary>
    private static async Task ProjectCatalogsAsync(IServiceProvider services,
        ICollection<string>? warnings, CancellationToken ct)
    {
        var previous = PreviousCatalogSpecs(services.GetRequiredService<ModuleRegistry>());
        var declarations = CoreRecordTypes.All.SkipWhile(spec => spec != CoreRecordTypes.Unit)
            .Concat(previous.Where(IsWorkLine));
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ModuleTypeProjector));
        if (await TryProjectAsync(declarations) is not { } conflict) return;

        Report($"Проекция справочников ожидает сверки: после отката прежний проектор "
            + $"не сможет сохранить схему типа «{conflict.Code}». {conflict.Reason}");

        // Если единиц ещё не было, повторяем без создания новой цели. На базе с единицами
        // сохраняем прежнюю цепочку работ и отдельно пробуем номенклатуру.
        if (!conflict.HadUnits && await TryProjectAsync(declarations.Where(spec => spec != CoreRecordTypes.Unit)) is null)
            return;
        await TryProjectAsync([CoreRecordTypes.Nomenclature]);

        async Task<(string Code, string Reason, bool HadUnits)?> TryProjectAsync(IEnumerable<ModuleTypeSpec> specs)
        {
            await using var scope = services.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var db = provider.GetRequiredService<AppDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var mediator = provider.GetRequiredService<IMediator>();
            var tags = provider.GetRequiredService<TagCatalog>();
            var planned = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
            var locked = CoreCatalogProjectionHandler.ProjectionTypeIds(specs, planned);
            await CatalogTypeReplacementLock.LockForChangesAsync(db, locked, ct);
            await using var definitions = await provider.GetRequiredService<IDocumentTypeRepository>().BeginDefinitionEditAsync(ct);
            // Снимок читаем после ожидания писателей карточек и под блокировкой изменения схем.
            var before = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
            if (!CoreCatalogProjectionHandler.ProjectionTypeIds(specs, before).IsSubsetOf(locked))
                throw new ConflictException("Состав справочников изменился во время подготовки проекции. Повторите операцию.");
            var oldConflicts = ModuleTypeProjectionHandler.PreviousCatalogConflicts(previous, before, tags, before);
            var deferred = new List<string>();
            var skipped = new List<ModuleTypeSpec>();

            foreach (var spec in specs.Where(spec => TypeOwner.IsCore(spec.Module)))
            {
                var result = await mediator.Send(new ProjectCoreCatalogCommand(spec), ct);
                if (result.Reason is { } reason)
                    deferred.Add($"Справочник «{spec.Code}» ожидает предварительной сверки: {reason}");
                if (result.NeedsCreation && await ProjectTypeAsync(mediator, spec, ct) is null)
                    skipped.Add(spec);
            }

            // Новые цели открывают прежнее объявление сведений строки. Проверяем его до записи.
            var after = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
            var newConflicts = ModuleTypeProjectionHandler.PreviousCatalogConflicts(previous, after, tags, before)
                .Except(oldConflicts).ToArray();
            if (newConflicts.Length > 0)
            {
                var (code, reason) = newConflicts[0];
                return await RollbackAsync(code, reason);
            }
            foreach (var spec in specs.Where(spec => !TypeOwner.IsCore(spec.Module)))
            {
                try
                {
                    if (await ProjectTypeAsync(mediator, spec, ct) is null) skipped.Add(spec);
                }
                catch (ConflictException error)
                {
                    return await RollbackAsync(spec.Code, error.Message);
                }
            }

            await transaction.CommitAsync(ct);
            foreach (var message in deferred) Report(message);
            foreach (var spec in skipped) await LogSkipAsync(provider, spec, ct, warnings);
            return null;

            async Task<(string, string, bool)> RollbackAsync(string code, string reason)
            {
                await transaction.RollbackAsync(ct);
                return (code, reason, CoreDirectories.CompatibleRoots(before, CoreRecordTypes.UnitCode).Any());
            }
        }

        void Report(string message)
        {
            log.LogWarning("{Reason}", message);
            warnings?.Add(message);
        }
    }
}
