using System.Text.Json;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Settings;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Состояние подбора по ID связи. Ключ, метка и таблица связей остаются читаемыми для 3.6.16.</summary>
public sealed class MaterialLinkHistory(AppDbContext db) : IMaterialLinkHistory
{
    private const string Prefix = "quality-link:";
    private static string Key(Guid id) => $"{Prefix}{id:N}";

    // У связей из 3.6.16 остался только ключ. До первой проекции фиксируем те роли,
    // которые однозначны по исходным схемам. Повторный запуск сохраняет прежний снимок.
    public async Task CaptureLegacyAsync(CancellationToken ct)
    {
        // При откате 3.6.16 удаляет связи обычным способом, без обработки служебного снимка.
        await RemoveOrphansAsync(db, ct);
        var candidates = await db.MaterialQualityLinks.AsNoTracking()
            .Where(link => link.MaterialKey.Length >= 32 && !db.ServiceState.Any(state =>
                state.Key == Prefix + link.Id.ToString().Replace("-", "")))
            .Select(link => new { link.Id, link.MaterialKey, link.QualityDocumentId }).ToListAsync(ct);
        var missing = candidates.Where(link => MaterialLinkSnapshotBuilder.ContainsUuid(link.MaterialKey)).ToArray();
        if (missing.Length == 0) return;

        var builder = new MaterialLinkSnapshotBuilder(await db.DocumentTypes.AsNoTracking().ToListAsync(ct));
        foreach (var batch in missing.Chunk(500))
        {
            var data = JsonSerializer.Serialize(batch.Select(link => new
            {
                link.Id, link.MaterialKey, link.QualityDocumentId,
                Key = Key(link.Id), Snapshot = builder.Capture(link.MaterialKey, null),
            }));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO service_state ("Id", "Key", "Data", "CreatedAt", "UpdatedAt")
                SELECT gen_random_uuid(), item."Key", item."Snapshot", now(), now()
                FROM jsonb_to_recordset({data}::jsonb) AS item(
                    "Id" uuid, "MaterialKey" text, "QualityDocumentId" uuid, "Key" text, "Snapshot" jsonb)
                JOIN material_quality_links AS link USING ("Id", "MaterialKey", "QualityDocumentId")
                FOR KEY SHARE OF link
                ON CONFLICT ("Key") DO NOTHING
                """, ct);
        }
    }

    public async Task<Dictionary<Guid, MaterialLinkSnapshot>> ReadAsync(IEnumerable<Guid> linkIds, CancellationToken ct)
    {
        var ids = linkIds.Distinct().ToDictionary(Key);
        if (ids.Count == 0) return [];
        var keys = ids.Keys.ToArray();
        var rows = await db.ServiceState.AsNoTracking().Where(row => keys.Contains(row.Key)).ToListAsync(ct);
        return rows.ToDictionary(row => ids[row.Key], row => row.Data.Deserialize<MaterialLinkSnapshot>()!);
    }

    public async Task StageAsync(IReadOnlyDictionary<Guid, MaterialLinkSnapshot?> snapshots, CancellationToken ct)
    {
        if (snapshots.Count == 0) return;
        var keys = snapshots.Keys.Select(Key).ToArray();
        var rows = await db.ServiceState.Where(row => keys.Contains(row.Key)).ToDictionaryAsync(row => row.Key, ct);
        foreach (var (id, snapshot) in snapshots)
        {
            var key = Key(id);
            var existing = rows.GetValueOrDefault(key);
            if (snapshot is null)
            {
                if (existing is not null) db.ServiceState.Remove(existing);
                continue;
            }
            var data = JsonSerializer.SerializeToDocument(snapshot);
            if (existing is null) db.ServiceState.Add(ServiceStateEntity.Create(key, data));
            else existing.Update(data);
        }
    }

    internal static async Task RemoveDeletedAsync(AppDbContext db, CancellationToken ct)
    {
        var deleted = db.ChangeTracker.Entries<MaterialQualityLink>()
            .Where(entry => entry.State == EntityState.Deleted).Select(entry => entry.Entity.Id).ToHashSet();
        var certificates = db.ChangeTracker.Entries<QualityDocument>()
            .Where(entry => entry.State == EntityState.Deleted).Select(entry => entry.Entity.Id).ToArray();
        // Каскад по FK может удалить связь из другой области, которую каскад комплекта не загрузил.
        if (certificates.Length > 0)
            deleted.UnionWith(await db.MaterialQualityLinks.Where(link => certificates.Contains(link.QualityDocumentId))
                .Select(link => link.Id).ToListAsync(ct));
        await new MaterialLinkHistory(db).StageAsync(
            deleted.ToDictionary(id => id, _ => (MaterialLinkSnapshot?)null), ct);
    }

    internal static Task RemoveOrphansAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM service_state AS state
            WHERE state."Key" LIKE {Prefix + "%"} AND NOT EXISTS (
                SELECT 1 FROM material_quality_links AS link
                WHERE state."Key" = {Prefix} || replace(link."Id"::text, '-', '')
            )
            """, ct);
}
