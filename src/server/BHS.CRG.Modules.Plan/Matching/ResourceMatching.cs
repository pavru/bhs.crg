using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Modules.Plan.Matching;

/// <summary>Выбор сметчика, который надо запомнить: ресурс → позиция номенклатуры.</summary>
public sealed record ResourceToRemember(ResourceMatchKey Key, Guid NomenclatureId);

/// <summary>
/// Запомненные сопоставления ресурсов (change <c>plan-08-matching</c>, ТЗ PLAN-9.1): найти, вспомнить, запомнить.
/// По образцу <see cref="RateMatching" /> и <c>SupplierMatching</c> модуля <c>costs</c>.
/// </summary>
public static class ResourceMatching
{
    /// <summary>Для импорта и подсказок подходят только правила пары «наименование, единица».</summary>
    public static async Task<Dictionary<string, ResourceMatch>> FindAsync(
        PlanDbContext db, IEnumerable<ResourceMatchKey> keys, CancellationToken ct)
    {
        var hashes = keys.Select(k => k.Hash).Distinct().ToArray();
        if (hashes.Length == 0) return [];

        return await db.ResourceMatches.AsNoTracking()
            .Where(m => m.Kind == ResourceMatchKind.NameAndUnit && hashes.Contains(m.KeyHash))
            .ToDictionaryAsync(m => m.KeyHash, ct);
    }

    public static ResourceMatch? Recall(
        IReadOnlyDictionary<string, ResourceMatch> known, string? name, string? unit) =>
        ResourceMatchKey.Of(name, unit) is { } key ? known.GetValueOrDefault(key.Hash) : null;

    /// <summary>
    /// Позиция номенклатуры, на которую ставят НОВУЮ ссылку: в справочнике номенклатуры и не в архиве (ТЗ
    /// CORE-34.4). Справочник не назначен — отказ словами, а не «позиции нет».
    /// </summary>
    public static async Task<ModuleCatalogRef> ResolveAsync(IModuleCatalog catalog, Guid nomenclatureId, CancellationToken ct)
    {
        var position = (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, [nomenclatureId], ct)
                ?? throw new InvalidRequestException(EstimateRowReferences.NoNomenclature))
            .FirstOrDefault(r => r.Id == nomenclatureId)
            ?? throw new InvalidRequestException("Такой позиции номенклатуры нет — её удалили либо это запись другого вида.");
        return position.Archived
            ? throw new InvalidRequestException(
                $"Позиция «{position.DisplayName}» в архиве — новая ссылка на неё не записывается. Выберите действующую " +
                "либо верните эту из архива.")
            : position;
    }

    /// <summary>Запомнить выбор: новое сопоставление либо замена прежнего (<see cref="Remembering{TMatch}" />).</summary>
    public static Task<MatchMemory> RememberAsync(
        PlanDbContext db, IReadOnlyList<ResourceToRemember> chosen, IModuleUser user, CancellationToken ct)
    {
        if (chosen.Count == 0) return Task.FromResult(MatchMemory.Nothing);
        var hashes = chosen.Select(c => c.Key.Hash).ToList();
        return Remembering<ResourceMatch>.SaveAsync(db, async token =>
        {
            var known = await db.ResourceMatches.Where(m => m.Kind == ResourceMatchKind.NameAndUnit && hashes.Contains(m.KeyHash))
                .ToListAsync(token);
            int remembered = 0, replaced = 0;
            foreach (var (key, nomenclatureId) in chosen)
            {
                var match = known.FirstOrDefault(m => m.KeyHash == key.Hash);
                if (match is null)
                {
                    db.ResourceMatches.Add(ResourceMatch.Create(key, nomenclatureId, user.Id, user.Name));
                    remembered++;
                }
                else if (match.NomenclatureId != nomenclatureId)
                {
                    match.Point(key.Source, nomenclatureId, user.Id, user.Name);
                    remembered++;
                    replaced++;
                }
            }
            return (remembered, replaced);
        }, ct);
    }

    /// <summary>Запомнить, не дав отказу запоминания стать отказом сопоставления: материал к этому мгновению записан.</summary>
    public static Task<MatchMemory> RememberSafelyAsync(
        PlanDbContext db, IReadOnlyList<ResourceToRemember> chosen, IModuleUser user, ILogger log, CancellationToken ct) =>
        Remembering<ResourceMatch>.SafelyAsync(db, () => RememberAsync(db, chosen, user, ct), chosen.Count, log);
}
