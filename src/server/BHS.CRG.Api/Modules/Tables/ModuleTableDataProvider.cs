using System.Globalization;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Tables;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Modules.Tables;

namespace BHS.CRG.Api.Modules.Tables;

/// <summary>
/// Таблица модуля как системный набор данных — второй потребитель того же объявления (ТЗ CORE-33,
/// CORE-24; задача G1b, issue #1089).
///
/// <para><b>Поставщик на КАЖДУЮ таблицу</b>, а не один на все: объявление набора — свойство
/// поставщика (<see cref="ISystemDataProvider.Declaration" />), и у таблиц оно разное — свой модуль,
/// свой ключ, своя граница выдачи. Один поставщик со «средним» объявлением открыл бы все таблицы по
/// ключу самой открытой.</para>
///
/// <para>Строки берёт у <see cref="ModuleTableService" />, то есть тем же путём, что экран: колонка
/// без права приходит в набор колонкой без значений, а причина — оговоркой к данным. Исчезни она
/// из набора, разметка источника на неё выглядела бы как «поле удалено».</para>
/// </summary>
public sealed class ModuleTableDataProvider(ModuleTableEntry entry, ModuleTableService tables) : ISystemDataProvider
{
    /// <summary>Маркер источника: <c>system:table:costs.invoices</c>.</summary>
    public static string MarkerOf(ModuleTableEntry entry) => SystemDataSets.TableMarkerPrefix + entry.Address;

    public SystemDataSetDeclaration Declaration { get; } = new(
        entry.Module,
        entry.Table.Requires,
        entry.Table.Isolation switch
        {
            ModuleTableIsolation.None => SystemDataSetIsolation.None,
            ModuleTableIsolation.PerUser => SystemDataSetIsolation.PerUser,
            _ => SystemDataSetIsolation.Unset,
        },
        // Все строки границы — по исходу каждая (work-07); какая подписала эти данные, говорит результат
        // чтения (DataSetParseResult.Boundary), и выбирает её ворота набора (BoundaryFor).
        [.. entry.Table.Boundaries.Select(b => b.Text)],
        ColumnsByRight: entry.Table.RecordFieldAccess is not null || entry.Table.Columns.Any(c => c.Requires is not null));

    /// <summary>Адрес таблицы — для сторожа объявлений: имя класса у всех таблиц одно.</summary>
    public string Address => entry.Address;

    /// <summary>
    /// Без учёта регистра — как <see cref="ModuleTableCatalog.Find" />: один адрес на обоих путях.
    /// Маркер с колонками (источник из моста, G3b) — тоже наш: колонки не меняют, чья это таблица.
    /// </summary>
    public bool Handles(string marker) =>
        SystemDataSets.TryParseTableMarker(marker, out var address, out _)
        && string.Equals(address, entry.Address, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Таблица модуля живёт на уровне системы: её строки не зависят от места набора. Предлагать её
    /// на стройке значило бы обещать отбор по стройке, которого здесь нет (он — G1c).
    /// </summary>
    public async Task<IReadOnlyList<DataSetSourceInfo>> GetCandidatesAsync(
        CatalogScope scope, Guid? scopeId, DataAccess access, CancellationToken ct)
    {
        if (scope != CatalogScope.System) return [];
        var provided = await ProvideAsync(MarkerOf(entry), scope, scopeId, access, ct);
        return [new DataSetSourceInfo(entry.Table.Title, MarkerOf(entry), provided.Columns, provided.Rows.Count,
            Warning: provided.Warning)];
    }

    public async Task<DataSetParseResult> ProvideAsync(
        string marker, CatalogScope scope, Guid? scopeId, DataAccess access, CancellationToken ct)
    {
        // Уровень — здесь, а не только в кандидатах: источник создают и запросом мимо списка.
        SystemDataSetRules.EnsureSystemLevel(scope, entry.Table.Title);

        // Отказ здесь — дефект, а не ответ пользователю: до поставщика доходят только через ворота
        // набора (SystemDataSetGate), а они проверяют то же самое — систему, модуль и ключ таблицы.
        // Колонки — из маркера, если их выбрал мост (G3b, issue #1096); иначе все. Колонку, которой
        // в таблице больше нет, служба таблиц отдаёт закрытой с причиной — источник не отказывает.
        SystemDataSets.TryParseTableMarker(marker, out _, out var wanted);
        var (table, refusal) = await tables.ReadAsync(entry.Address, access, new TableRequest(Columns: wanted), ct);
        // Кроме одного отказа: данные без подписи (work-07). Ворота тут ни при чём — служба строк модуля не
        // назвала исход, — и человек с агентом получают причину отказом 409, а не ошибкой ядра.
        if (table is null)
        {
            if (refusal is { Unsigned: true }) SystemDataSetRules.RefuseUnsigned(refusal.Error);
            throw new InvalidOperationException(
                $"Ворота набора пропустили к таблице «{entry.Address}», а служба таблиц отказала: {refusal!.Error}");
        }
        // Подпись набора — только та, что дала служба таблиц. Без неё ворота набора взяли бы объявленную
        // строку как есть, с местом «{sites}» вместо числа строек (BoundaryFor). Так бывает у выключенного
        // модуля: строк не читали, исхода нет, и подписать пустую выдачу нечем.
        SystemDataSetRules.EnsureSigned(entry.Table.Title, table.Boundary,
            table.State is null ? "служба таблиц не назвала границу выдачи" : "модуль выключен, и исхода отбора нет");
        // Колонка, чьё значение зависит от отбора, в набор не едет: набор отбирает строки САМ, уже
        // после чтения, и «доля по разноске» посчиталась бы здесь без отбора — полной суммой под
        // именем доли. В наборе остаётся колонка с постоянным смыслом.
        var kept = table.Columns.Where(c => !c.DependsOnFilter).ToList();
        var keys = kept.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var rows = table.Rows.Select(r => Strings(r, keys)).ToList();

        var columns = kept
            .Select(c => new DataSetColumnInfo(c.Key, [.. rows
                .Select(r => r.GetValueOrDefault(c.Key))
                .OfType<string>().Where(v => v.Length > 0).Distinct().Take(3)]))
            .ToList();

        // Закрытые колонки остаются колонками; почему они пусты — говорит оговорка. Перечисляем
        // заголовками: ключ «ВТомЧислеНДС» человеку ничего не говорит.
        var closed = kept.Where(c => c.Unavailable is not null).ToList();
        var warning = closed.Count == 0
            ? null
            : string.Join("; ", closed.GroupBy(c => c.Reason).Select(g =>
                $"{(g.Count() == 1 ? "колонка" : "колонки")} {string.Join(", ", g.Select(c => $"«{c.Label}»"))} " +
                $"без значений: {g.Key}"));

        // Виды колонок едут с данными: отбор источника сравнивает по виду — так же, как запрос к
        // базе у экрана таблицы. По закрытой колонке отбор отказывает, а не находит «ничего».
        var types = new DataSetColumnTypes(
            kept.Where(c => c.Unavailable is null).ToDictionary(c => c.Key, c => c.Kind, StringComparer.Ordinal),
            closed.ToDictionary(c => c.Key, c => c.Reason ?? "", StringComparer.Ordinal),
            kept.Where(c => c.Options is not null).ToDictionary(c => c.Key, c => c.Options!, StringComparer.Ordinal));

        // Граница применившегося исхода — та же строка, что у экрана и выгрузки: набор и MCP подписывают
        // данные ею, а не первой объявленной (ТЗ CORE-24.3).
        return new DataSetParseResult(columns, rows, warning is null ? null : Capitalize(warning),
            Boundary: table.Boundary, Types: types, Reason: table.Reason);
    }

    private static IReadOnlyDictionary<string, string?> Strings(
        IReadOnlyDictionary<string, object?> row, HashSet<string> keys) =>
        row.Where(p => keys.Contains(p.Key)).ToDictionary(p => p.Key, p => Text(p.Value), StringComparer.Ordinal);

    /// <summary>Значения наборов — строки; числа и даты — в неизменном виде, а не в виде сервера.</summary>
    private static string? Text(object? value) => value switch
    {
        null => null,
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        // Перечень — одной клеткой, тем разделителем, каким её разберёт условие отбора.
        IEnumerable<string> items => TableConditions.Join(items),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
