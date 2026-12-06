using System.Text.Json.Serialization;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Matching;
using BHS.CRG.Modules.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.Endpoints;

/// <summary>
/// Материалы редакции по материалу (change <c>plan-31-estimate-ui-carriers</c>, D10, ТЗ PLAN-9.1): один материал
/// файла стоит в десятках строк, и сопоставлять его ресурсы по одному — десятки одинаковых решений. Группа —
/// нормализованные наименование и единица из файла; <c>GET …/materials</c> читает группы, <c>PUT …/materials/match</c>
/// сопоставляет все ресурсы группы одной фиксацией.
///
/// <para><b>Ворота и версия</b> — как у материала строки (<see cref="ResourceMatchEndpoints" />): чтение — правом
/// <c>plan.estimate.read</c>, сопоставление — <c>plan.estimate.edit</c> с версией редакции в <c>If-Match</c>.
/// Цена и стоимость — только с <c>plan.estimate.cost</c>.</para>
///
/// <para>⚠️ Чтение ОДНОЙ редакции для показа, а не план стройки — суммы плана только <see cref="PlanRows.Current" />.</para>
/// </summary>
public static class RevisionMaterialsEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/plan/revisions/{id:guid}/materials", ListAsync)
            .WithTags("Сметы").RequireAuthorization(AppPolicies.Permission(PlanModule.EstimateRead));
        endpoints.MapPut("/api/plan/revisions/{id:guid}/materials/match", MatchAsync)
            .WithTags("Сметы").RequireAuthorization(AppPolicies.Permission(PlanModule.EstimateEdit));
    }

    private static async Task<IResult> ListAsync(Guid id, PlanDbContext db, IModuleUser user, CancellationToken ct)
    {
        if (!await db.EstimateRevisions.AnyAsync(r => r.Id == id, ct))
            throw new NotFoundException("Редакция не найдена — возможно, её удалили.");
        var hidden = await EstimateViews.HiddenAsync(user, ct);
        var groups = await GroupsAsync(db.EstimateRowMaterials.AsNoTracking(), db.EstimateRows.AsNoTracking(), id, ct);
        return Results.Ok(new RevisionMaterialsDto([.. groups.Select(g => View(g, hidden is null))], hidden));
    }

    private static async Task<IResult> MatchAsync(
        Guid id, MaterialGroupMatchRequest body, HttpRequest request, PlanDbContext db, MaterialMatching matching,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Key))
            throw new InvalidRequestException("Группа не названа («key») — поле «key» из чтения материалов редакции.");
        if (body.NomenclatureId is not { } nomenclature)
            throw new InvalidRequestException("Позиция номенклатуры не названа («nomenclatureId»).");
        if (!IsGroupKey(body.Key))
            throw new InvalidRequestException("Ключ группы устарел или записан неверно — перечитайте материалы редакции.");
        var revision = await db.EstimateRevisions.FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new NotFoundException("Редакция не найдена — возможно, её удалили.");
        EstimateEndpoints.EnsureSeen(request, db.VersionOf(revision), "Редакцию", "редакцию");

        // Канонизация общая с импортом. Читаем реквизиты только этой редакции, отслеживаем только выбранную группу.
        var candidates = await (from m in db.EstimateRowMaterials
                                join r in db.EstimateRows on m.RowId equals r.Id
                                where r.RevisionId == id
                                orderby r.Order, m.Order
                                select new { m.Id, m.SourceName, m.SourceUnit }).ToListAsync(ct);
        var ids = candidates
            .Where(m => KeyOf(EstimateMaterialIdentity.Of(m.SourceName, m.SourceUnit), m.Id) == body.Key)
            .Select(m => m.Id).ToArray();
        if (ids.Length == 0)
            throw new NotFoundException("Такого материала в редакции нет — перечитайте материалы редакции.");
        var tracked = await db.EstimateRowMaterials.Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        if (tracked.Count != ids.Length)
            throw new ConflictException("Материалы редакции изменились — перечитайте редакцию.");
        var materials = ids.Select(resourceId => tracked[resourceId])
            .Where(m => body.OnlyUnmatched != true || m.Unmatched).ToList();
        if (materials.Count == 0)
            return Results.Ok(new MaterialGroupMatchDto(0, 0, db.VersionOf(revision), MatchMemory.Nothing));

        var (matched, memory) = await matching.MatchGroupAsync(revision, materials, nomenclature, body.Remember ?? true, ct);
        return Results.Ok(new MaterialGroupMatchDto(materials.Count, matched, db.VersionOf(revision), memory));
    }

    /// <summary>Материал файла и его ресурсы в строках редакции — в порядке первого появления.</summary>
    private sealed record Group(string Key, bool CanRemember, int Rows, IReadOnlyList<EstimateRowMaterial> Materials);

    /// <param name="materials">Материалы — все или уже отобранные; отслеживание задаёт вызывающий у обоих источников.</param>
    private static async Task<List<Group>> GroupsAsync(
        IQueryable<EstimateRowMaterial> materials, IQueryable<EstimateRow> rows, Guid revisionId, CancellationToken ct)
    {
        var all = await (from m in materials
                         join r in rows on m.RowId equals r.Id
                         where r.RevisionId == revisionId
                         orderby r.Order, m.Order
                         select new { Material = m, r.Id })
            .ToListAsync(ct);
        return
        [
            .. all.Select(x =>
                {
                    var pair = EstimateMaterialIdentity.Of(x.Material.SourceName, x.Material.SourceUnit);
                    return new { x.Material, x.Id, Key = KeyOf(pair, x.Material.Id), CanRemember = pair.IsComplete };
                })
                .GroupBy(x => (x.Key, x.CanRemember))
                .Select(g => new Group(g.Key.Key, g.Key.CanRemember, g.Select(x => x.Id).Distinct().Count(),
                    [.. g.Select(x => x.Material)])),
        ];
    }

    private const string PairPrefix = "v2.";
    private const string OccurrencePrefix = "v2.resource.";

    private static string KeyOf(EstimateMaterialIdentity identity, Guid resourceId) =>
        identity.IsComplete ? PairPrefix + identity.Hash : OccurrencePrefix + resourceId.ToString("N");

    private static bool IsGroupKey(string key) =>
        (key.Length == PairPrefix.Length + ResourceMatch.KeyHashLength && key.StartsWith(PairPrefix, StringComparison.Ordinal)
            && key[PairPrefix.Length..].All(char.IsAsciiHexDigitLower))
        || (key.StartsWith(OccurrencePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(key.AsSpan(OccurrencePrefix.Length), "N", out _));

    private static MaterialGroupDto View(Group g, bool cost)
    {
        var first = g.Materials[0];
        var positions = g.Materials.Select(m => m.NomenclatureId).Distinct().ToList();
        var unmatched = g.Materials.Count(m => m.Unmatched);
        var marks = new List<PlanMark>(2);
        if (unmatched > 0)
            marks.Add(new("unmatched", unmatched == g.Materials.Count
                ? "Не сопоставлен: нет позиции номенклатуры"
                : $"Не сопоставлено ресурсов: {unmatched} из {g.Materials.Count}"));
        if (positions.OfType<Guid>().Count() > 1)
            marks.Add(new("mixed", "Ресурсы материала сопоставлены с разными позициями номенклатуры"));

        var prices = g.Materials.Select(m => m.UnitPrice).Distinct().ToList();
        var commonPrice = prices is [{ } price] && g.Materials.All(m => m.UnitPriceBasis == ResourceTaxBasis.ExcludingVat)
            ? (decimal?)price : null;
        var codes = g.Materials.Select(m => m.SourceCode).OfType<string>().Distinct().ToList();
        var representative = g.Materials.FirstOrDefault(m => m.Unmatched) ?? first;
        return new MaterialGroupDto(
            g.Key, first.SourceName, codes is [var onlyCode] ? onlyCode : null, first.SourceUnit, g.Rows,
            g.Materials.Sum(m => m.Quantity), positions is [{ } only] ? only : null, marks,
            codes, representative.Id, g.CanRemember,
            g.Materials.Where(m => m.Unmatched).Select(m => m.RowId).Distinct().Count(),
            cost
                ? new MaterialCostDto(commonPrice,
                    g.Materials.All(m => m.Amount is not null) ? g.Materials.Sum(m => m.Amount!.Value) : null,
                    commonPrice is not null ? ResourceTaxBasis.ExcludingVat : ResourceTaxBasis.Unknown,
                    g.Materials.All(m => m.Amount is not null && m.AmountBasis == ResourceTaxBasis.ExcludingVat)
                        ? ResourceTaxBasis.ExcludingVat : ResourceTaxBasis.Unknown)
                : null);
    }
}

/// <param name="Remember">Запомнить по полной паре «наименование, единица»; не названо — запомнить.</param>
/// <param name="OnlyUnmatched">Очередь сопоставляет только вхождения без карточки.</param>
public sealed record MaterialGroupMatchRequest(string? Key, Guid? NomenclatureId, bool? Remember, bool? OnlyUnmatched);

/// <param name="Key">Ключ группы — его называет <c>PUT …/materials/match</c>.</param>
/// <param name="Rows">Строк редакции, где стоит материал.</param>
/// <param name="Quantity">Количество по всем строкам — в единице файла.</param>
/// <param name="NomenclatureId">Позиция номенклатуры, если у всех ресурсов группы она одна.</param>
/// <param name="Marks"><c>unmatched</c> — есть ресурсы без позиции; <c>mixed</c> — позиции у ресурсов разные.</param>
/// <param name="Cost">Цена единицы (если у всех одна) и стоимость — только с <c>plan.estimate.cost</c>.</param>
public sealed record MaterialGroupDto(
    string Key, string SourceName, string? SourceCode, string? SourceUnit, int Rows, decimal Quantity,
    Guid? NomenclatureId, IReadOnlyList<PlanMark> Marks,
    IReadOnlyList<string> SourceCodes, Guid ResourceId, bool CanRemember, int UnmatchedRows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MaterialCostDto? Cost);

public sealed record RevisionMaterialsDto(
    IReadOnlyList<MaterialGroupDto> Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<HiddenPart>? Hidden);

/// <param name="Resources">Ресурсов в группе.</param>
/// <param name="Matched">Из них получили позицию этим запросом; остальные уже стояли на ней.</param>
/// <param name="Version">Новая версия редакции — её называет следующая правка.</param>
public sealed record MaterialGroupMatchDto(int Resources, int Matched, string Version, MatchMemory Memory);
