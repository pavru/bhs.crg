using BHS.CRG.Modules.Plan.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Tests.Plan;

public class PlanMoneyViolationStorageTests
{
    private static readonly string[] EstimateCostColumns =
    [
        "conjuncture_items.selected_price",
        "conjuncture_offers.price",
        "conjuncture_offers.price_with_vat",
        "estimate_imports.parsed",
        "estimate_row_materials.amount",
        "estimate_row_materials.unit_price",
        "estimate_rows.data",
        "estimate_rows.total",
        "estimate_rows.unit_cost",
    ];

    private static readonly string[] SalePriceColumns =
    [
        "offer_lines.amount",
        "offer_lines.price",
        "offer_lines.price_list_price",
        "offer_versions.content",
        "offers.data",
        "offers.lines_total",
        "offers.total",
        "offers.vat_amount",
        "price_list_entries.price",
    ];

    private static readonly Dictionary<string, string> NonAmountColumns = new(StringComparer.Ordinal)
    {
        ["calendar_years.hours_per_shift"] = "длительность смены в часах",
        ["conjuncture_offers.vat"] = "ставка НДС в процентах",
        ["distribution_carry_over.new_volume"] = "объём новой строки сметы",
        ["distribution_carry_over.parts"] = "части распределения: разделы и объёмы",
        ["distribution_carry_over.source_volume"] = "объём исходной строки сметы",
        ["distribution_parts.quantity"] = "объём части распределения",
        ["estimate_imports.skipped"] = "реквизиты пропущенных позиций и причины пропуска",
        ["estimate_imports.unparsed"] = "адрес, строка и причина отказа разбора",
        ["estimate_row_labor.man_hours"] = "норма труда в человеко-часах",
        ["estimate_row_materials.quantity"] = "количество материала",
        ["estimate_rows.factor"] = "коэффициент пересчёта объёма",
        ["estimate_rows.source_volume"] = "исходный объём",
        ["estimate_rows.volume"] = "объём после пересчёта",
        ["estimate_work_assignments.factor"] = "коэффициент пересчёта объёма назначения",
        ["estimate_work_assignments.volume"] = "явный или рассчитанный объём работы",
        ["offer_lines.markup"] = "ставка наценки в процентах",
        ["offer_lines.volume"] = "объём строки КП",
        ["offer_section_markups.markup"] = "ставка наценки раздела в процентах",
        ["offers.markup"] = "ставка наценки КП в процентах",
        ["offers.vat_rate"] = "ставка НДС в процентах",
        ["position_fact_allocations.parts"] = "рабочие объёмы разноски и ссылки на назначения в строках сметы",
        ["rate_matches.assignment_template"] = "виды работ, единицы, роли и коэффициенты шаблона",
        ["rate_matches.factor"] = "коэффициент пересчёта объёма",
        ["schedule_works.volume"] = "объём работы графика",
        ["volume_statement_lines.quantity"] = "объём позиции ведомости",
    };

    [Fact]
    public void Перепись_классифицирует_числовые_суммы_и_структурированные_данные_схемы_plan()
    {
        var options = new DbContextOptionsBuilder<PlanDbContext>();
        PlanDbContext.Configure(options, "Host=127.0.0.1;Database=never");
        using var context = new PlanDbContext(options.Options);

        // Сверяем физические колонки EF, включая JSON со снимками и результатами импорта.
        var modelColumns = context.Model.GetRelationalModel().Tables
            .Where(table => table.Schema == PlanDbContext.SchemaName)
            .SelectMany(table => table.Columns.Where(column => MayContainAmount(column.StoreType))
                .Select(column => $"{table.Name}.{column.Name}"))
            .ToHashSet(StringComparer.Ordinal);
        var declared = EstimateCostColumns.Concat(SalePriceColumns).Concat(NonAmountColumns.Keys).ToArray();

        Assert.NotEmpty(modelColumns);
        Assert.Equal(declared.Length, declared.Distinct(StringComparer.Ordinal).Count());
        Assert.True(modelColumns.SetEquals(declared),
            $"Без классификации в plan: {string.Join(", ", modelColumns.Except(declared).Order())}. " +
            $"Устаревшие записи: {string.Join(", ", declared.Except(modelColumns).Order())}.");
    }

    private static bool MayContainAmount(string storeType)
    {
        var type = storeType.Split('(', 2)[0];
        return type is "numeric" or "decimal" or "money" or "real" or "double precision" or "json" or "jsonb";
    }

    internal static async Task CheckSeededColumnsAsync(PlanDbContext context, decimal estimate, decimal sale)
    {
        await context.Database.OpenConnectionAsync();
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var columns = await ReadColumnsAsync(connection);
        using var names = new NpgsqlCommandBuilder();
        var estimateHits = new HashSet<string>(StringComparer.Ordinal);
        var saleHits = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in columns.GroupBy(column => (column.Schema, column.Table)))
        {
            var table = $"{names.QuoteIdentifier(group.Key.Schema)}.{names.QuoteIdentifier(group.Key.Table)}";
            var fields = group.Select(column => column.Column).ToArray();
            var expressions = fields.SelectMany(field => new[] { "estimate", "sale" }.Select(marker =>
                $"coalesce(bool_or({names.QuoteIdentifier(field)}::text ~ @{marker}), false)"));
            await using var query = new NpgsqlCommand($"SELECT {string.Join(", ", expressions)} FROM {table}", connection);
            query.Parameters.AddWithValue("estimate", PlanMoneyViolationTests.FormattedMarkerPattern(estimate));
            query.Parameters.AddWithValue("sale", PlanMoneyViolationTests.FormattedMarkerPattern(sale));
            await using var rows = await query.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync(), $"Нет результата для {table}.");
            for (var index = 0; index < fields.Length; index++)
            {
                var path = $"{group.Key.Schema}.{group.Key.Table}.{fields[index]}";
                if (rows.GetBoolean(index * 2)) estimateHits.Add(path);
                if (rows.GetBoolean(index * 2 + 1)) saleHits.Add(path);
            }
        }

        AssertColumns(estimateHits, EstimateCostColumns, "себестоимость");
        AssertColumns(saleHits, SalePriceColumns, "цена продажи");
    }

    private static void AssertColumns(HashSet<string> hits, IEnumerable<string> classified, string category)
    {
        var expected = classified.Select(column => $"{PlanDbContext.SchemaName}.{column}").ToArray();
        var missing = expected.Except(hits).Order().ToArray();
        var unexpected = hits.Except(expected).Order().ToArray();
        Assert.True(missing.Length == 0 && unexpected.Length == 0,
            $"Хранение, {category}. Нет метки: {string.Join(", ", missing)}. Метка вне переписи: {string.Join(", ", unexpected)}.");
    }

    private static async Task<List<(string Schema, string Table, string Column)>> ReadColumnsAsync(NpgsqlConnection connection)
    {
        await using var query = new NpgsqlCommand("""
            SELECT c.table_schema, c.table_name, c.column_name
            FROM information_schema.columns c
            JOIN information_schema.tables t USING (table_catalog, table_schema, table_name)
            WHERE t.table_type = 'BASE TABLE'
              AND c.table_schema NOT IN ('pg_catalog', 'information_schema')
              AND c.data_type IN ('numeric', 'real', 'double precision', 'money', 'text', 'character varying', 'character', 'json', 'jsonb')
            ORDER BY c.table_schema, c.table_name, c.ordinal_position
            """, connection);
        var columns = new List<(string Schema, string Table, string Column)>();
        await using var rows = await query.ExecuteReaderAsync();
        while (await rows.ReadAsync()) columns.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        return columns;
    }
}
