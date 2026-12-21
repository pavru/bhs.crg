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
        BackupManifest manifest, RestoreStats stats, List<string> warnings, CancellationToken ct)
    {
        var items = manifest.MaterialQualityLinks ?? [];
        if (items.Length == 0) return;
        var existing = await db.MaterialQualityLinks.AsNoTracking()
            .Select(x => new { x.Id, x.Scope, x.ScopeId, x.MaterialKey, x.QualityDocumentId }).ToListAsync(ct);
        var byKey = existing.ToDictionary(x => (x.Scope, x.ScopeId, x.MaterialKey));
        var byId = existing.Select(x => x.Id).ToHashSet();
        var qualityIds = await db.QualityDocuments.Select(x => x.Id).ToHashSetAsync(ct);
        var restored = new List<(Guid TargetId, BackupMaterialQualityLink Item, bool SameCertificate)>();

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
            restored.Add((targetId, item, sameMaterial?.QualityDocumentId == item.QualityDocumentId));

            if (exists) updated++; else created++;
        }
        var history = new MaterialLinkHistory(db);
        var local = await history.ReadAsync(restored.Where(link => link.SameCertificate
            && link.Item.ConfirmedArticleSlots is null).Select(link => link.TargetId), ct);
        var sourceTypes = manifest.DocumentTypes.Select(type => type.Id).ToArray();
        // Фиксируем роль по схемам источника в той же транзакции, что и саму связь.
        var sourceRoles = restored.Any(link => NeedsSourceRole(link.Item))
            ? new MaterialLinkSnapshotBuilder(await db.DocumentTypes.AsNoTracking()
                .Where(type => sourceTypes.Contains(type.Id)).ToListAsync(ct))
            : null;
        var snapshots = restored.ToDictionary(link => link.TargetId,
            link => RestoredSnapshot(link.Item, local.GetValueOrDefault(link.TargetId), sourceRoles));
        await history.StageAsync(snapshots, ct);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        stats.Count("Связки с материалами", created, updated);
    }

    private static bool NeedsSourceRole(BackupMaterialQualityLink item) =>
        item.MaterialTypeId is null && item.ConfirmedArticleSlots is null && item.ArticleSlots is null
        && MaterialLinkSnapshotBuilder.ContainsUuid(item.MaterialKey);

    private static MaterialLinkSnapshot? RestoredSnapshot(BackupMaterialQualityLink item,
        MaterialLinkSnapshot? local, MaterialLinkSnapshotBuilder? sourceRoles)
    {
        var source = sourceRoles is not null && NeedsSourceRole(item) ? sourceRoles.Capture(item.MaterialKey, null) : null;
        if (item.ArticleSlots is null && item.MaterialTypeId is null && item.ConfirmedArticleSlots is null)
        {
            if (local is null) return source;
            // У 3.6.16 нет снимка. Подтверждаем лишь ранее записанные позиции и сохраняем уже доказанные.
            if (local.MaterialTypeId is not null || source?.ConfirmedArticleSlots is not { Length: > 0 } archiveSlots)
                return local;
            var known = local.ConfirmedArticleSlots ?? [];
            var confirmed = known.Union(archiveSlots.Intersect(local.ArticleSlots ?? [])).Order().ToArray();
            return confirmed.Length > known.Length ? local with { ConfirmedArticleSlots = confirmed } : local;
        }

        var confirmation = item.ConfirmedArticleSlots;
        if (confirmation is null && local?.ConfirmedArticleSlots is not null && local.MaterialTypeId == item.MaterialTypeId
            && local.ArticleSlots is not null && item.ArticleSlots is not null
            && local.ArticleSlots.AsSpan().SequenceEqual(item.ArticleSlots))
            confirmation = local.ConfirmedArticleSlots;
        return new(item.MaterialTypeId, item.ArticleSlots, confirmation);
    }
}
