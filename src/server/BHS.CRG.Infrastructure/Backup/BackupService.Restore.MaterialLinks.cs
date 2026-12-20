using BHS.CRG.Application.Backup;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    /// <summary>
    /// Связки «материал ↔ документ качества».
    ///
    /// Единственная из новых секций, которую нельзя раскладывать по одному лишь идентификатору:
    /// у таблицы есть УНИКАЛЬНЫЙ индекс по (уровень, носитель, ключ материала). Копия, снятая
    /// здесь, и связка, заведённая на целевой системе, описывают один и тот же материал разными
    /// строками — вставка по Id упёрлась бы в 23505, а он в этом коде означает не «пропустим одну
    /// строку», а откат ВСЕГО восстановления: администратор получил бы «Ошибка восстановления БД»
    /// и пустую систему. Поэтому сначала ищем по природному ключу и правим найденную строку.
    /// </summary>
    private async Task RestoreMaterialQualityLinksAsync(
        BackupMaterialQualityLink[] items, RestoreStats stats, List<string> warnings, CancellationToken ct)
    {
        if (items.Length == 0) return;
        var existing = await db.MaterialQualityLinks.AsNoTracking()
            .Select(x => new { x.Id, x.Scope, x.ScopeId, x.MaterialKey, x.QualityDocumentId }).ToListAsync(ct);
        var byKey = existing.ToDictionary(x => (x.Scope, x.ScopeId, x.MaterialKey));
        var byId = existing.Select(x => x.Id).ToHashSet();
        var qualityIds = await db.QualityDocuments.Select(x => x.Id).ToHashSetAsync(ct);
        var snapshots = new Dictionary<Guid, MaterialLinkSnapshot?>();
        var legacyIds = new List<Guid>();

        var (ok, orphans) = Split(items, i => qualityIds.Contains(i.QualityDocumentId));
        Warn(warnings, orphans.Count, "связок с материалами", "их документа качества нет");

        int created = 0, updated = 0;
        foreach (var item in ok)
        {
            if (!TryParseEnum<CatalogScope>(item.Scope, "уровень связки с материалом", warnings, out var scope))
                continue;

            // Тот же материал в том же месте — правим ТУ строку, какой бы идентификатор у неё ни
            // был: здесь личность связки задаёт материал, а не Id.
            var sameMaterial = byKey.GetValueOrDefault((scope, item.ScopeId, item.MaterialKey));
            var targetId = sameMaterial?.Id ?? item.Id;
            var exists = sameMaterial is not null || byId.Contains(item.Id);

            db.Entry(MaterialQualityLink.Restore(
                targetId, scope, item.ScopeId, item.MaterialKey, item.MaterialLabel,
                item.QualityDocumentId, item.CreatedAt, item.UpdatedAt)).State =
                exists ? EntityState.Modified : EntityState.Added;
            if (item.ArticleSlots is not null || item.MaterialTypeId is not null)
                snapshots[targetId] = new(item.MaterialTypeId, item.ArticleSlots);
            else
            {
                if (sameMaterial?.QualityDocumentId != item.QualityDocumentId)
                    snapshots[targetId] = null;
                if (MaterialLinkSnapshotBuilder.ContainsUuid(item.MaterialKey))
                    legacyIds.Add(targetId);
            }

            if (exists) updated++; else created++;
        }
        var history = new MaterialLinkHistory(db);
        await history.StageAsync(snapshots, ct);
        await db.SaveChangesAsync(ct);
        // Старые связи получают снимок в транзакции восстановления, пока редактор
        // не видит восстановленную схему и не может поменять назначение поля.
        if (legacyIds.Count > 0)
            await history.CaptureMissingAsync(ct, [.. legacyIds]);
        db.ChangeTracker.Clear();
        stats.Count("Связки с материалами", created, updated);
    }
}
