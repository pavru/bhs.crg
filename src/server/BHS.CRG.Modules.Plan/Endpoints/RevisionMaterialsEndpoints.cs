using System.Data;
using System.Text.Json.Serialization;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Schema;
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
        endpoints.MapGet("/api/plan/revisions/{id:guid}/materials/occurrences", OccurrencesAsync)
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

    private static async Task<IResult> OccurrencesAsync(
        Guid id, string key, string? source, int? offset, int? limit,
        PlanDbContext db, IModuleUser user, IModuleCatalog catalog, CancellationToken ct)
    {
        EnsureGroupKey(key);
        var kind = source switch
        {
            null => (EstimateRowKind?)null,
            "standalone" => EstimateRowKind.Material,
            "embedded" => EstimateRowKind.Work,
            _ => throw new InvalidRequestException("Источник материала должен быть «standalone» или «embedded»."),
        };
        var skip = offset ?? 0;
        if (skip < 0) throw new InvalidRequestException("Смещение страницы не может быть отрицательным.");
        // Версия, состав группы и показанная страница должны описывать одну редакцию до или после чужой правки.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        // Версия xmin — теневое свойство контекста и читается у отслеживаемой редакции.
        var revision = await db.EstimateRevisions.FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new NotFoundException("Редакция не найдена — возможно, её удалили.");
        var members = await MembersAsync(db, id, key, ct);
        var filtered = members.Where(m => kind is null || m.Kind == kind).ToList();
        var take = EstimateRowsEndpoints.PageSize(limit ?? 50);
        var pageIds = filtered.Skip(skip).Take(take).Select(m => m.Id).ToArray();

        var items = await (from m in db.EstimateRowMaterials.AsNoTracking()
                           join r in db.EstimateRows.AsNoTracking() on m.RowId equals r.Id
                           where r.RevisionId == id && pageIds.Contains(m.Id)
                           orderby r.Order, m.Order, m.Id
                           select new
                           {
                               Material = m, RowId = r.Id, RowOrder = r.Order, r.Name, r.Kind, r.RateCode,
                               r.Number, r.NumberInSection, r.LsrSectionCode, r.LsrSectionName,
                           }).ToListAsync(ct);
        await transaction.CommitAsync(ct);

        var targets = members.ToLookup(m => m.NomenclatureId);
        var targetIds = targets.Select(g => g.Key).OfType<Guid>().ToArray();
        var refs = targetIds.Length == 0 ? []
            : (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, targetIds, ct) ?? []);
        var byTarget = refs.ToDictionary(r => r.Id, r => new MaterialOccurrenceTargetDto(r.Id, r.DisplayName, r.Archived, false));
        MaterialOccurrenceTargetDto Target(Guid targetId) => byTarget.GetValueOrDefault(targetId)
            ?? new MaterialOccurrenceTargetDto(targetId, null, false, true);

        var hidden = await EstimateViews.HiddenAsync(user, ct);
        return Results.Ok(new MaterialOccurrencesDto(
            [.. items.Select(x => new MaterialOccurrenceDto(
                x.Material.Id, x.RowId, x.RowOrder, x.Name, x.Number ?? x.NumberInSection,
                x.LsrSectionCode is null && x.LsrSectionName is null ? null : new LsrSectionDto(x.LsrSectionCode, x.LsrSectionName),
                x.Kind == EstimateRowKind.Material ? "standalone" : "embedded",
                x.Material.SourceName, x.Material.SourceCode, Justification(x.Kind, x.RateCode, x.Material.SourceCode),
                x.Material.SourceUnit, x.Material.Quantity,
                x.Material.NomenclatureId is { } targetId ? Target(targetId) : null,
                hidden is null ? new MaterialCostDto(x.Material.UnitPrice, x.Material.Amount,
                    x.Material.UnitPriceBasis, x.Material.AmountBasis) : null))],
            filtered.Count, members.Count, skip < filtered.Count - take ? skip + take : null,
            [.. targets.Select(g => new MaterialOccurrenceTargetCountDto(g.Key is { } targetId ? Target(targetId) : null, g.Count()))],
            db.VersionOf(revision), revision.Frozen, hidden));
    }

    private static async Task<IResult> MatchAsync(
        Guid id, MaterialGroupMatchRequest body, HttpRequest request, PlanDbContext db, MaterialMatching matching,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Key))
            throw new InvalidRequestException("Группа не названа («key») — поле «key» из чтения материалов редакции.");
        if (body.NomenclatureId is not { } nomenclature)
            throw new InvalidRequestException("Позиция номенклатуры не названа («nomenclatureId»).");
        EnsureGroupKey(body.Key);
        var revision = await db.EstimateRevisions.FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new NotFoundException("Редакция не найдена — возможно, её удалили.");
        EstimateEndpoints.EnsureSeen(request, db.VersionOf(revision), "Редакцию", "редакцию");

        var members = await MembersAsync(db, id, body.Key, ct);
        var ids = members.Select(m => m.Id).ToArray();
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

    private sealed record Member(Guid Id, EstimateRowKind Kind, Guid? NomenclatureId, string Name, string? Unit);

    // Канонизация общая с импортом. Для страниц и записи сначала читаются лёгкие реквизиты одной редакции.
    private static async Task<List<Member>> MembersAsync(PlanDbContext db, Guid revisionId, string key, CancellationToken ct)
    {
        var candidates = await (from m in db.EstimateRowMaterials.AsNoTracking()
                                join r in db.EstimateRows.AsNoTracking() on m.RowId equals r.Id
                                where r.RevisionId == revisionId
                                orderby r.Order, m.Order, m.Id
                                select new Member(m.Id, r.Kind, m.NomenclatureId, m.SourceName, m.SourceUnit)).ToListAsync(ct);
        var members = candidates.Where(m => KeyOf(EstimateMaterialIdentity.Of(m.Name, m.Unit), m.Id) == key).ToList();
        return members.Count > 0 ? members
            : throw new NotFoundException("Такого материала в редакции нет — перечитайте материалы редакции.");
    }

    /// <summary>Материал файла и его ресурсы в строках редакции — в порядке первого появления.</summary>
    private sealed record Group(
        string Key, bool CanRemember, int Rows, int Standalone,
        IReadOnlyList<string> Justifications, IReadOnlyList<EstimateRowMaterial> Materials);

    /// <param name="materials">Материалы — все или уже отобранные; отслеживание задаёт вызывающий у обоих источников.</param>
    private static async Task<List<Group>> GroupsAsync(
        IQueryable<EstimateRowMaterial> materials, IQueryable<EstimateRow> rows, Guid revisionId, CancellationToken ct)
    {
        var all = await (from m in materials
                         join r in rows on m.RowId equals r.Id
                         where r.RevisionId == revisionId
                         orderby r.Order, m.Order
                         select new { Material = m, r.Id, r.Kind, r.RateCode })
            .ToListAsync(ct);
        return
        [
            .. all.Select(x =>
                {
                    var pair = EstimateMaterialIdentity.Of(x.Material.SourceName, x.Material.SourceUnit);
                    return new { x.Material, x.Id, x.Kind, x.RateCode, Key = KeyOf(pair, x.Material.Id), CanRemember = pair.IsComplete };
                })
                .GroupBy(x => (x.Key, x.CanRemember))
                .Select(g => new Group(g.Key.Key, g.Key.CanRemember, g.Select(x => x.Id).Distinct().Count(),
                    g.Count(x => x.Kind == EstimateRowKind.Material),
                    [.. g.Select(x => Justification(x.Kind, x.RateCode, x.Material.SourceCode)).OfType<string>().Distinct()],
                    [.. g.Select(x => x.Material)])),
        ];
    }

    private const string PairPrefix = "v2.";
    private const string OccurrencePrefix = "v2.resource.";

    // У позиции по КА обоснование может быть номером документа. Его хранят в строке, отдельно от кода материала.
    private static string? Justification(EstimateRowKind kind, string? rowCode, string? resourceCode) =>
        kind == EstimateRowKind.Material && !string.IsNullOrWhiteSpace(rowCode) ? rowCode : resourceCode;

    private static string KeyOf(EstimateMaterialIdentity identity, Guid resourceId) =>
        identity.IsComplete ? PairPrefix + identity.Hash : OccurrencePrefix + resourceId.ToString("N");

    private static void EnsureGroupKey(string key)
    {
        if (!IsGroupKey(key))
            throw new InvalidRequestException("Ключ группы устарел или записан неверно — перечитайте материалы редакции.");
    }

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
            codes, g.Justifications, representative.Id, g.CanRemember,
            g.Materials.Where(m => m.Unmatched).Select(m => m.RowId).Distinct().Count(),
            g.Standalone, g.Materials.Count - g.Standalone, unmatched,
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
    IReadOnlyList<string> SourceCodes, IReadOnlyList<string> Justifications, Guid ResourceId, bool CanRemember, int UnmatchedRows,
    int StandaloneOccurrences, int EmbeddedOccurrences, int UnmatchedOccurrences,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MaterialCostDto? Cost);

public sealed record RevisionMaterialsDto(
    IReadOnlyList<MaterialGroupDto> Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<HiddenPart>? Hidden);

public sealed record MaterialOccurrenceTargetDto(Guid Id, string? Name, bool Archived, bool Missing);

public sealed record MaterialOccurrenceTargetCountDto(MaterialOccurrenceTargetDto? Target, int Count);

public sealed record MaterialOccurrenceDto(
    Guid Id, Guid RowId, int RowOrder, string RowName, string? RowNumber, LsrSectionDto? Section, string Source,
    string Name, string? Code, string? Justification, string? Unit, decimal Quantity, MaterialOccurrenceTargetDto? Target,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MaterialCostDto? Cost);

/// <param name="Targets">Все текущие цели группы и их охват, включая вхождения без цели и за пределами страницы.</param>
/// <param name="Version">Версия редакции, которую следует использовать после просмотра охвата.</param>
public sealed record MaterialOccurrencesDto(
    IReadOnlyList<MaterialOccurrenceDto> Items, int Total, int GroupTotal, int? NextOffset,
    IReadOnlyList<MaterialOccurrenceTargetCountDto> Targets, string Version, bool Frozen,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<HiddenPart>? Hidden);

/// <param name="Resources">Ресурсов в группе.</param>
/// <param name="Matched">Из них получили позицию этим запросом; остальные уже стояли на ней.</param>
/// <param name="Version">Новая версия редакции — её называет следующая правка.</param>
public sealed record MaterialGroupMatchDto(int Resources, int Matched, string Version, MatchMemory Memory);
