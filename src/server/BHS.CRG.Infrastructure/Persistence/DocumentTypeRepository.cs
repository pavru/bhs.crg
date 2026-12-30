using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BHS.CRG.Infrastructure.Persistence;

public sealed class DocumentTypeRepository(AppDbContext db) : Repository<DocumentType>(db), IDocumentTypeRepository
{
    private const string DefinitionConflict = "Определения типов сейчас сохраняются. Повторите операцию.";

    private sealed record TypeAncestor(Guid Id, Guid? ParentId, string Code);

    public async Task SaveMetadataAsync(DocumentType type, CancellationToken ct)
    {
        // Тип отслеживается. Update пометил бы изменённой и схему, которую пишут отдельно.
        await SaveChangesAsync(ct);
        await Db.Entry(type).ReloadAsync(ct);
    }

    public async Task SaveWithReferencesAsync(IEnumerable<Guid> references, CancellationToken ct)
    {
        foreach (var id in references.Distinct().Order())
            await CatalogTypeReplacementLock.EnsureReferenceAsync(Db, id, ct);
        await SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<DocumentType>> ReadStableDefinitionsAsync(CancellationToken ct)
    {
        EnsureWriteTransaction();

        // Карточки уже заблокированы. Если импорт идёт от типов к карточкам,
        // освобождаем карточки и предлагаем повторить операцию.
        await LockAsync($"LOCK TABLE document_types IN SHARE MODE NOWAIT", ct);
        return await Db.DocumentTypes.AsNoTracking().ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DocumentType>> ReadUnitDefinitionsForObjectWriteAsync(
        IReadOnlySet<Guid> typeIds, CancellationToken ct)
    {
        EnsureWriteTransaction();
        // Continue-source занимает таблицу карточек до записи определений. Берём право на запись
        // карточек до блокировки определений и возвращаем конфликт, если восстановление опередило нас.
        await LockAsync($"LOCK TABLE domain_objects IN ROW EXCLUSIVE MODE NOWAIT", ct,
            "Карточки сейчас проверяются другой операцией. Повторите сохранение.");

        // Проекция держит определения от редактирования. Несвязанные цепочки можно читать и
        // удерживать построчно, не мешая проекции записывать схему своего справочника.
        List<TypeAncestor> ancestors;
        try
        {
            ancestors = await Db.Database.SqlQuery<TypeAncestor>($"""
                WITH RECURSIVE ancestors AS (
                    SELECT "Id", "ParentId" FROM document_types WHERE "Id" = ANY({typeIds.ToArray()})
                    UNION
                    SELECT parent."Id", parent."ParentId"
                    FROM document_types parent JOIN ancestors child ON parent."Id" = child."ParentId"
                )
                SELECT definition."Id", definition."ParentId", definition."Code"
                FROM document_types definition
                WHERE definition."Id" IN (SELECT "Id" FROM ancestors)
                ORDER BY definition."Id" FOR SHARE OF definition NOWAIT
                """).ToListAsync(ct);
        }
        catch (Exception ex) when (ex is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }
            or InvalidOperationException { InnerException: PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable } })
        {
            throw new ConflictException(DefinitionConflict);
        }

        // Пока брали построчные блокировки, правка могла уже сменить родителя. Каждый родитель
        // в прочитанной цепочке должен быть среди фактически удерживаемых строк.
        var locked = ancestors.Select(type => type.Id).ToHashSet();
        if (ancestors.Any(type => type.ParentId is { } parent && !locked.Contains(parent)))
            throw new ConflictException(DefinitionConflict);

        // У старой карточки тип может отсутствовать. Полная блокировка защищает этот результат
        // до конца операции и позволяет проверить права, если тип уже вернулся из копии.
        // Полные определения нужны и для исключения семейства номенклатуры из единиц.
        return !locked.IsSupersetOf(typeIds)
            || ancestors.Any(type => string.Equals(type.Code, CoreRecordTypes.UnitCode, StringComparison.OrdinalIgnoreCase))
            ? await ReadStableDefinitionsAsync(ct) : [];
    }

    private void EnsureWriteTransaction()
    {
        if (Db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Для чтения защищённых определений нужна транзакция блокировки карточек.");
    }

    public async Task<IDocumentTypeEdit> BeginDefinitionEditAsync(CancellationToken ct, Guid? removingTypeId = null)
    {
        var own = Db.Database.CurrentTransaction is null ? await Db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            // До проверки использования и в том же порядке, что восстановление: сначала тип.
            if (removingTypeId is { } id)
                await CatalogTypeReplacementLock.EnsureRemovalAsync(Db, id, ct,
                    "Тип используется другой операцией. Повторите удаление.");

            // Самостоятельная правка ещё не брала блокировок и может дождаться предыдущей.
            if (own is null)
                await LockAsync($"LOCK TABLE document_types IN SHARE ROW EXCLUSIVE MODE NOWAIT", ct);
            else
                await LockAsync($"LOCK TABLE document_types IN SHARE ROW EXCLUSIVE MODE", ct);
            return new DefinitionEdit(own);
        }
        catch
        {
            if (own is not null) await own.DisposeAsync();
            throw;
        }
    }

    private async Task LockAsync(FormattableString sql, CancellationToken ct, string conflict = DefinitionConflict)
    {
        try
        {
            await Db.Database.ExecuteSqlInterpolatedAsync(sql, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new ConflictException(conflict);
        }
    }

    private sealed class DefinitionEdit(IDbContextTransaction? own) : IDocumentTypeEdit
    {
        public Task CommitAsync(CancellationToken ct) => own?.CommitAsync(ct) ?? Task.CompletedTask;
        public ValueTask DisposeAsync() => own?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
