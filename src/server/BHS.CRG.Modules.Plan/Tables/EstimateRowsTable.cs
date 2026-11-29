using System.Text.Json;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Tables;
using Microsoft.EntityFrameworkCore;
using static BHS.CRG.Modules.Tables.ModuleTableColumnKind;

namespace BHS.CRG.Modules.Plan.Tables;

internal sealed class EstimateRowsTable(
    PlanDbContext db, IModuleConstructions constructions, IModuleWorkTypes workTypes,
    IModulePlanItems planItems, IModuleUnits units) : IModuleTableRows
{
    private const string Site = "Стройка", EstimateName = "Смета", Revision = "Редакция", Section = "РазделЛСР";
    private const string Rate = "Шифр", Name = "НаименованиеСтроки", WorkType = "ВидРаботы", Item = "ПозицияПеречня";
    private const string Volume = "Объём", Unit = "Единица", Distributed = "Распределено", Match = "Сопоставлено";
    private const string UnitCost = "СтоимостьЕдиницы", Total = "Итого", EstimateKey = "КлючСметы";
    private const string Matched = "Да", NoWorkType = "Нет вида работы", NoPosition = "Нет позиции перечня";
    private const string NoWorkTypeOrPosition = "Нет вида работы и позиции перечня", Material = "Материал";

    internal static readonly ModuleTable Declaration = new(
        "estimate-rows", "Строки смет", "строка действующей редакции сметы", PlanModule.EstimateRead, ModuleTableIsolation.None,
        ModuleTableBoundary.Only("Строки действующих редакций смет всех строек; стоимость — по праву на себестоимость"),
        [
            new(Site, "Стройка", Text, Sites: true),
            new(EstimateName, "Смета", Text),
            new(Revision, "Редакция", Number),
            new(Section, "Раздел ЛСР", Text),
            new(Rate, "Шифр", Text),
            new(Name, "Наименование строки", Text),
            new(WorkType, "Вид работы", Text),
            new(Item, "Позиция перечня", Text),
            new(Volume, "Объём", Number),
            new(Unit, "Единица", Text),
            new(Distributed, "Распределено", Number),
            new(Match, "Сопоставлено", Choice, Options: [Matched, NoWorkType, NoPosition, NoWorkTypeOrPosition, Material]),
            new(UnitCost, "Стоимость единицы", Number, PlanModule.EstimateCost, "себестоимость сметы"),
            new(Total, "Итого", Number, PlanModule.EstimateCost, "себестоимость сметы"),
            new(EstimateKey, "Ключ сметы", Text, OnDemand: true),
        ],
        typeof(EstimateRowsTable), RecordType: PlanRecordTypes.EstimateRowCode,
        Views: [new("rows", "Строки смет",
            [Site, EstimateName, Revision, Section, Rate, Name, WorkType, Item, Volume, Unit, Distributed, Match, UnitCost, Total],
            Filters: [Site, EstimateName, Section, Rate, Name, WorkType, Match])],
        MissingRowIsNotFound: true,
        RecordFieldAccess: new(PlanModule.EstimateCost, "себестоимость сметы"));

    public async Task<ModuleTablePage> ReadAsync(ModuleTableQuery query, CancellationToken ct)
    {
        var cost = query.Reader.Allows(PlanModule.EstimateCost);
        var rows = from row in PlanRows.CurrentRevisionRows(db).AsNoTracking()
                   join revision in db.EstimateRevisions.AsNoTracking() on row.RevisionId equals revision.Id
                   join estimate in db.Estimates.AsNoTracking() on revision.EstimateId equals estimate.Id
                   select new Cells
                   {
                       Id = row.Id,
                       EstimateId = estimate.Id,
                       SiteId = estimate.ConstructionId,
                       EstimateName = estimate.Name,
                       Revision = revision.Number,
                       Section = row.LsrSectionName ?? row.LsrSectionCode,
                       Rate = row.RateCode,
                       Name = row.Name,
                       WorkTypeId = row.WorkTypeId,
                       PlanItemId = row.PlanItemId,
                       Volume = row.SourceVolume,
                       Unit = row.SourceUnit,
                       Distributed = db.DistributionParts.Where(p => p.RowId == row.Id).Sum(p => p.Quantity),
                       Match = row.Kind == EstimateRowKind.Material ? MatchState.Material
                           : row.WorkTypeId == null && row.PlanItemId == null ? MatchState.NoWorkTypeOrPosition
                           : row.WorkTypeId == null ? MatchState.NoWorkType
                           : row.PlanItemId == null ? MatchState.NoPosition : MatchState.Matched,
                       UnitCost = cost ? row.UnitCost : null,
                       Total = cost ? row.Total : null,
                       Data = cost ? row.Data : null,
                       Order = row.Order,
                   };
        if (query.Row is { } key)
            rows = Guid.TryParseExact(key, "D", out var id) && id.ToString() == key
                ? rows.Where(r => r.Id == id)
                : rows.Where(_ => false);

        var constructionsList = await constructions.ListAsync(ct);
        var sites = constructionsList.ToDictionary(s => s.Id, s => s.Name);
        var needsLabels = UsesLookup(query, WorkType) || UsesLookup(query, Item);
        var labels = LookupLabels.Empty;
        if (needsLabels)
        {
            var itemIds = await rows.Where(r => r.PlanItemId != null).Select(r => r.PlanItemId!.Value).Distinct().ToArrayAsync(ct);
            var typeIds = await rows.Where(r => r.WorkTypeId != null).Select(r => r.WorkTypeId!.Value).Distinct().ToArrayAsync(ct);
            labels = await LabelsAsync(itemIds, typeIds, constructionsList, ct);
        }
        var sql = TableSql<Cells>.Describe(Declaration, columns => columns
            .Lookup(Site, r => (Guid?)r.SiteId, sites)
            .Text(EstimateName, r => r.EstimateName)
            .Number(Revision, r => r.Revision)
            .Text(Section, r => r.Section)
            .Text(Rate, r => r.Rate)
            .Text(Name, r => r.Name)
            .Lookup(WorkType, r => r.WorkTypeId, labels.WorkTypes)
            .Lookup(Item, r => r.PlanItemId, labels.Items)
            .Number(Volume, r => r.Volume)
            .Text(Unit, r => r.Unit)
            .Number(Distributed, r => r.Distributed)
            .Choice(Match, r => (MatchState?)r.Match, Matches)
            .Number(UnitCost, r => r.UnitCost)
            .Number(Total, r => r.Total)
            .Text(EstimateKey, r => r.EstimateId.ToString())
            .Fields(key => r => EstimateModel.FieldText(r.Data, key)));
        var filtered = sql.Where(rows, query.Filter);
        var count = await filtered.CountAsync(ct);
        var totals = await sql.TotalsAsync(filtered, query.Totals, ct);
        var sorted = (sql.OrderBy(filtered, query.Sort) ?? filtered.OrderBy(r => r.EstimateName))
            .ThenBy(r => r.EstimateId).ThenBy(r => r.Order).ThenBy(r => r.Id);
        var page = sorted.Skip(query.Offset);
        if (query.Limit is { } limit) page = page.Take(limit);
        var read = await page.ToListAsync(ct);
        if (!needsLabels && read.Count > 0 && (query.Columns.Contains(WorkType) || query.Columns.Contains(Item)))
        {
            var itemIds = read.Select(r => r.PlanItemId).OfType<Guid>().Distinct().ToArray();
            var typeIds = read.Select(r => r.WorkTypeId).OfType<Guid>().Distinct().ToArray();
            labels = await LabelsAsync(itemIds, typeIds, constructionsList, ct);
        }
        return new([.. read.Select(r => Values(r, sites, labels, query.Columns))], count, totals,
            Keys: [.. read.Select(r => r.Id.ToString())]);
    }

    private static bool UsesLookup(ModuleTableQuery query, string column) =>
        TableFilters.Mentions(query.Filter, column) || query.Sort?.Any(s => s.Column == column) == true
        || query.Totals?.ContainsKey(column) == true;

    private async Task<LookupLabels> LabelsAsync(Guid[] itemIds, Guid[] typeIds,
        IReadOnlyList<ModuleConstruction> sites, CancellationToken ct)
    {
        var items = itemIds.Length == 0 ? [] : await planItems.GetAsync(itemIds, ct);
        var types = typeIds.Length == 0 ? [] : await workTypes.GetAsync(typeIds, ct) ?? [];
        var unitIds = items.Select(i => i.Key.UnitId).Distinct().ToArray();
        var knownUnits = unitIds.Length == 0 ? [] : await units.GetAsync(unitIds, ct) ?? [];
        var sectionNames = sites.SelectMany(s => s.Sections).ToDictionary(s => s.Id, s => s.Name);
        var typeNames = types.ToDictionary(t => t.Id, t => t.DisplayName);
        var unitNames = knownUnits.ToDictionary(u => u.Id, u => u.Name);
        return new(typeNames, items.ToDictionary(i => i.Id, i =>
        {
            var type = typeNames.GetValueOrDefault(i.Key.WorkTypeId, "Вид работы недоступен");
            var section = i.Key.SectionId is { } id ? sectionNames.GetValueOrDefault(id, "Раздел недоступен") : "Стройка в целом";
            return string.Join(" · ", new[] { type, section, unitNames.GetValueOrDefault(i.Key.UnitId) }.OfType<string>());
        }));
    }

    private static IReadOnlyDictionary<string, object?> Values(Cells row, IReadOnlyDictionary<Guid, string> sites,
        LookupLabels labels, IReadOnlySet<string> columns)
    {
        var values = new Dictionary<string, object?>
        {
            [Site] = sites.GetValueOrDefault(row.SiteId),
            [EstimateName] = row.EstimateName,
            [Revision] = (decimal)row.Revision,
            [Section] = row.Section,
            [Rate] = row.Rate,
            [Name] = row.Name,
            [WorkType] = Label(labels.WorkTypes, row.WorkTypeId),
            [Item] = Label(labels.Items, row.PlanItemId),
            [Volume] = row.Volume,
            [Unit] = row.Unit,
            [Distributed] = row.Distributed,
            [Match] = Matches[row.Match],
            [UnitCost] = row.UnitCost,
            [Total] = row.Total,
            [EstimateKey] = row.EstimateId.ToString(),
        };
        if (row.Data is null) return values;
        using var data = JsonDocument.Parse(row.Data);
        foreach (var field in data.RootElement.EnumerateObject())
            if (columns.Contains(field.Name) && !values.ContainsKey(field.Name))
                values[field.Name] = field.Value.ValueKind switch
                {
                    JsonValueKind.Number when field.Value.TryGetDecimal(out var value) => value,
                    JsonValueKind.Number => field.Value.GetRawText(),
                    JsonValueKind.String => field.Value.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
        return values;
    }

    private static string? Label(IReadOnlyDictionary<Guid, string> labels, Guid? id) =>
        id is { } key ? labels.GetValueOrDefault(key) : null;

    private enum MatchState { Matched, NoWorkType, NoPosition, NoWorkTypeOrPosition, Material }

    private static readonly IReadOnlyDictionary<MatchState, string> Matches = new Dictionary<MatchState, string>
    {
        [MatchState.Matched] = Matched,
        [MatchState.NoWorkType] = NoWorkType,
        [MatchState.NoPosition] = NoPosition,
        [MatchState.NoWorkTypeOrPosition] = NoWorkTypeOrPosition,
        [MatchState.Material] = Material,
    };

    private sealed record LookupLabels(IReadOnlyDictionary<Guid, string> WorkTypes, IReadOnlyDictionary<Guid, string> Items)
    {
        public static readonly LookupLabels Empty = new(new Dictionary<Guid, string>(), new Dictionary<Guid, string>());
    }

    private sealed class Cells
    {
        public Guid Id { get; init; }
        public Guid EstimateId { get; init; }
        public Guid SiteId { get; init; }
        public string EstimateName { get; init; } = "";
        public int Revision { get; init; }
        public string? Section { get; init; }
        public string? Rate { get; init; }
        public string Name { get; init; } = "";
        public Guid? WorkTypeId { get; init; }
        public Guid? PlanItemId { get; init; }
        public decimal? Volume { get; init; }
        public string? Unit { get; init; }
        public decimal Distributed { get; init; }
        public MatchState Match { get; init; }
        public decimal? UnitCost { get; init; }
        public decimal? Total { get; init; }
        public string? Data { get; init; }
        public int Order { get; init; }
    }
}
