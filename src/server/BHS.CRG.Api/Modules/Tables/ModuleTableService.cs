using BHS.CRG.Api.Modules.Ports;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Schema;
using BHS.CRG.Application.Tables;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Tables;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Modules.Tables;

/// <summary>
/// Таблицы модулей для обоих потребителей — экрана и набора данных (ТЗ CORE-33, CORE-24; задача G1b,
/// issue #1089).
///
/// <para><b>Одна служба на двух потребителей нарочно.</b> Состав колонок, причины недоступности и
/// вычистка закрытых значений живут здесь и только здесь: заведи набор данных свой путь, и права на
/// суммы проверялись бы в двух местах — то есть однажды в одном.</para>
///
/// <para><b>Сколько объявлено, столько и приходит.</b> Колонка без права приходит с причиной «нет права
/// на суммы», запрошенная, но исчезнувшая из типа — «поле удалено из типа», таблица выключенного
/// модуля — всеми колонками с «модуль выключен». Меньше колонок не приходит никогда: три отсутствия
/// иначе стали бы на экране одним дефисом.</para>
/// </summary>
public sealed partial class ModuleTableService(ModuleTableCatalog catalog, AppDbContext db, IServiceProvider services)
{
    /// <summary>Таблицы, которые спрашивающий может открыть, — включённых модулей и по его ключам.</summary>
    public IReadOnlyList<TableListItemDto> List(DataAccess access) =>
        [.. catalog.All
            .Where(e => !access.IsSystem && access.EnabledModules.Contains(e.Module) && access.Allows(e.Table.Requires))
            .Select(e => new TableListItemDto(e.Address, e.Table.Title, e.Table.Grain, e.Module))];

    /// <param name="request">Что просит потребитель. Колонка сохранённого представления, которой в
    /// таблице больше нет, приходит с причиной «поле удалено из типа». Отбор, сортировку и страницу
    /// исполняет служба модуля запросом к своей базе (G1c); итог считается по всему отбору.</param>
    /// <returns>Таблица либо отказ — кодом ответа и текстом. Отказ возвращается, а не бросается: слой
    /// Api отвечает кодами, а набор данных до этой службы доходит только через ворота набора, где те
    /// же проверки уже отказали своими словами.</returns>
    public async Task<(TableDto? Table, TableRefusal? Refusal)> ReadAsync(
        string address, DataAccess access, TableRequest request, CancellationToken ct)
    {
        var (table, _, refusal) = await ReadWithColumnsAsync(address, access, request, ct);
        return (table, refusal);
    }

    /// <summary>
    /// То же, что <see cref="ReadAsync" />, и вдобавок ВСЕ колонки таблицы с причинами — тем же
    /// открытием. Нужно выгрузке (G3b, issue #1096): отбор в шапке файла называет колонки своими
    /// именами, а стоять он может на колонке, которой среди выгруженных нет. Второе открытие ради
    /// подписей перечитало бы схемы типов и могло бы разойтись с первым (ревью PR #1326).
    /// </summary>
    public async Task<(TableDto? Table, IReadOnlyList<TableColumnDto> All, TableRefusal? Refusal)> ReadWithColumnsAsync(
        string address, DataAccess access, TableRequest request, CancellationToken ct)
    {
        var requested = request.Columns;
        var (opened, denied) = await OpenAsync(address, access, ct);
        if (opened is null) return (null, [], denied);
        var (entry, columns) = (opened.Entry, opened.Columns);
        var table = entry.Table;

        // Запрошенное поле схемы у выключенного модуля всё равно приходит: своим ключом, с той же
        // причиной, а не «удалено из типа» — про тип здесь не известно ничего.
        if (opened.Off is { } off)
            return (Dto(entry, [.. Mark(columns, requested).Select(c => c with
            {
                Unavailable = TableColumnReasons.ModuleOff, Reason = off,
            })], [], TableColumnReasons.ModuleOff), columns, null);

        var marked = Mark(columns, requested).ToList();

        // Два множества, и путать их нельзя. ОТКРЫТЫЕ — всё, что человеку можно: по ним идут отбор,
        // сортировка и итог, даже если колонки нет на экране. ПОКАЗАННЫЕ — открытые из запрошенных:
        // только они едут в строках, иначе `?columns=Номер` тащил бы в каждой строке всю таблицу.
        var open = columns.Where(c => c.Unavailable is null).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var shown = marked.Where(c => c.Unavailable is null).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        // Параметр доступа — тот же, что у межмодульных контрактов (ModuleReadersPort.From): система
        // сюда не доходит, ворота отказали ей выше, — и службе строк не приходится гадать, кто спросил.
        var (query, refusal) = ModuleTableQueries.Build(
            table.Title, columns, open, shown, request, ModuleReadersPort.From(access));
        if (query is null) return (null, columns, refusal);

        var rows = (IModuleTableRows)services.GetRequiredService(table.Reader);
        var page = await rows.ReadAsync(query, ct);

        // Подпись — ДО строк: данные, которым не нашлось границы выдачи, не отдаются вовсе (ТЗ CORE-24.3).
        var (boundary, outcome, unsigned) = BoundaryOf(table, page.Outcome);
        if (unsigned is not null) return (null, columns, unsigned);

        // Ключ — у каждой строки или ни у одной: список короче строк сдвинул бы ключи, и панель
        // открыла бы соседнюю строку под именем выбранной.
        if (page.Keys is { } keys && keys.Count != page.Rows.Count)
            throw new InvalidOperationException(
                $"Служба строк таблицы «{table.Title}» отдала строк — {page.Rows.Count}, а ключей — {keys.Count}.");

        if (query.Row is { } row)
        {
            if (page.Keys is null)
                return (null, columns, new(StatusCodes.Status409Conflict,
                    $"Таблица «{table.Title}» строку по ключу не отдаёт: её служба ключей строк не называет."));

            // Служба, не заметившая ключа, отдала бы всю страницу — и первая её строка сошла бы за
            // запрошенную. Это ошибка модуля, а не человека: останавливаемся, а не отвечаем чужой строкой.
            if (page.Keys.Any(k => k != row))
                throw new InvalidOperationException(
                    $"Служба строк таблицы «{table.Title}» на запрос строки «{row}» отдала другие строки.");

            if (table.MissingRowIsNotFound && page.Keys.Count == 0)
                return (null, columns, new(StatusCodes.Status404NotFound, "Такой строки нет."));
        }

        // Подпись смысла — только колонке, объявленной зависящей от отбора, и только открытой: служба
        // строк не переименовывает чужие колонки и не подписывает то, чего человек не видит.
        var noted = marked.Select(c => c.DependsOnFilter && c.Unavailable is null
            && page.Notes is { } notes && notes.TryGetValue(c.Key, out var note) ? c with { Note = note } : c).ToList();

        // Сомнение службы строк («проверено не всё») — полем ТАБЛИЦЫ, а не подписью колонки: отбирать
        // можно и по колонке, которой на экране нет, и тогда пустая выдача без этого слова читалась бы
        // как «всё на месте» (ревью PR #1240). Только по открытым колонкам — о закрытой не говорим.
        var doubts = (page.Doubts ?? new Dictionary<string, string>())
            .Where(d => open.Contains(d.Key))
            .Select(d => new TableDoubtDto(d.Key, columns.First(c => c.Key == d.Key).Label, d.Value)).ToList();

        // Вычистка — здесь, а не в службе модуля: служба вправе не считать закрытое, но гарантия
        // обязана стоять в одном месте. Забытое службой значение суммы иначе ушло бы наружу.
        return (Dto(entry, noted, [.. page.Rows.Select(r => Only(r, shown))]) with
        {
            Boundary = boundary,
            BoundaryOutcome = outcome,
            Reason = page.Outcome?.Reason,
            Count = page.Count,
            Offset = request.Offset,
            Limit = request.Limit,
            Totals = page.Totals.Where(t => open.Contains(t.Key)).ToDictionary(
                t => t.Key, t => ModuleTableQueries.Total(t.Value, query.Totals![t.Key]), StringComparer.Ordinal),
            Keys = page.Keys,
            Doubts = doubts.Count == 0 ? null : doubts,
            Breakdown = ModuleTableBreakdowns.Build(table, query, page, columns, open,
                // Журнала может не быть у службы, собранной без хоста (тесты ядра); молчать он тогда вправе.
                services.GetService<ILogger<ModuleTableService>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ModuleTableService>.Instance),
        }, columns, null);
    }

    /// <summary>
    /// Таблица без строк: все её колонки с причинами (G1e, issue #1092). Те же ворота, что у строк, —
    /// проверки стоят в <see cref="OpenAsync" /> один раз, и описание не может открыться тому, кому
    /// закрыты строки.
    /// </summary>
    public async Task<(TableDeclarationDto? Table, TableRefusal? Refusal)> DescribeAsync(
        string address, DataAccess access, CancellationToken ct)
    {
        var (opened, denied) = await OpenAsync(address, access, ct);
        if (opened is null) return (null, denied);

        var (entry, table) = (opened.Entry, opened.Entry.Table);
        return (new(entry.Address, table.Title, table.Grain, table.StaticBoundary, opened.Columns,
            opened.Off is null ? null : TableColumnReasons.ModuleOff,
            opened.Off is null ? Views(table) : [],
            // У выключенного модуля строк нет — и вести из них некуда.
            opened.Off is null ? table.RecordType : null,
            opened.Off is null ? ModuleTableExport.MaxRows : null), null);
    }

    /// <summary>
    /// Готовые представления таблицы — как объявил модуль. Правами не сужаются: представление называет
    /// колонки, а закрыта ли колонка этому человеку, говорит сама колонка — и экран покажет её причину
    /// так же, как у представления, собранного руками.
    /// </summary>
    private static IReadOnlyList<TableViewDto> Views(ModuleTable table) => [.. (table.Views ?? [])
        .Select(v => new TableViewDto(
            v.Code, v.Title, v.Columns,
            [.. (v.Sort ?? []).Select(s => new TableSortRequest(s.Column, s.Descending))],
            [.. (v.Totals ?? []).Select(t => new TableViewTotalDto(t.Column, t.Aggregate))],
            v.Pinned, v.Filters ?? []))];

    /// <summary>Таблица, открытая спрашивающему: её колонки с причинами и, если модуль выключен, чем.</summary>
    /// <param name="Columns">ВСЕ колонки таблицы, закрытые — с причиной.</param>
    /// <param name="Off">Причина «модуль выключен» словами; null — модуль включён.</param>
    private sealed record Opened(ModuleTableEntry Entry, List<TableColumnDto> Columns, string? Off);

    /// <summary>Ворота таблицы — одни на строки и на описание.</summary>
    private async Task<(Opened? Table, TableRefusal? Refusal)> OpenAsync(
        string address, DataAccess access, CancellationToken ct)
    {
        if (catalog.Find(address) is not { } entry)
            return (null, new(StatusCodes.Status404NotFound, $"Таблицы «{address}» нет ни у одного модуля сборки."));
        var table = entry.Table;

        // Система — первой, как в воротах наборов: у неё нет ни ключей, ни списка модулей, и любая
        // другая проверка ответила бы ей неверной причиной.
        if (access.IsSystem)
            return (null, new(StatusCodes.Status409Conflict,
                $"Таблица «{table.Title}» отдаёт строки только по правам человека, а их здесь нет " +
                $"({access.SystemReason})."));

        // Модуль выключен — не отказ, а состояние: колонки приходят все, с этой причиной, строк нет.
        // Объявление — не данные модуля, и показать, ЧТО выключено, честнее, чем пустой 404.
        //
        // ⚠️ Только ОБЪЯВЛЕННЫЕ колонки, без полей схемы типа. Ключа таблицы здесь не проверить — у
        // выключенного модуля его нет ни у кого, — поэтому отвечаем тем, что и так лежит в коде
        // модуля, а не схемой заказчика (ревью PR #1130).
        if (!access.EnabledModules.Contains(entry.Module))
        {
            var off = TableColumnReasons.ModuleOffText(entry.ModuleTitle);
            return (new(entry, [.. Declared(table).Select(c => c with
            {
                Unavailable = TableColumnReasons.ModuleOff, Reason = off,
            })], off), null);
        }

        if (!access.Allows(table.Requires))
            return (null, new(StatusCodes.Status403Forbidden,
                $"Таблица «{table.Title}» открывается ключом «{table.Requires}», а у «{access.Who}» его нет."));

        // Причина «нет права» ставится ВСЕМ колонкам таблицы, а не только запрошенным: отбирать и
        // сортировать можно и по колонке, которой на экране нет, — и по закрытой нельзя всё равно.
        var (availableColumns, schemaKeys) = await ColumnsAsync(table, ct);
        var fieldAccess = table.RecordFieldAccess is { } policy && !access.Allows(policy.Requires) ? policy : null;
        var columns = availableColumns
            .Select(c => Closed(table, c.Key, access, schemaKeys.Contains(c.Key) ? fieldAccess : null) is { } closed
                ? c with
                {
                    Unavailable = TableColumnReasons.NoRight,
                    Reason = TableColumnReasons.NoRightText(closed.Hides),
                    Requires = closed.Requires,
                }
                : c)
            .ToList();
        return (new(entry, columns, null), null);
    }

    /// <summary>Колонки таблицы: системные модуля, затем поля схемы типа, которых среди системных нет.</summary>
    private async Task<(List<TableColumnDto> Columns, HashSet<string> SchemaKeys)> ColumnsAsync(
        ModuleTable table, CancellationToken ct)
    {
        var columns = Declared(table);
        if (table.RecordType is null) return (columns, []);

        // Типов немного, а эффективная схема требует цепочки предков — грузим все разом.
        var types = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
        var type = types.Values.FirstOrDefault(t => t.Code == table.RecordType);
        if (type is null) return (columns, []);

        var system = columns.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var schemaFields = DocumentTypeSchemaReader.EffectiveFields(type.Id, types);
        var fields = schemaFields
            // Расчётное поле в данных не лежит, нескалярное в клетку не ложится.
            .Where(f => !system.Contains(f.Key) && !f.Computed && SchemaFieldKinds.IsScalar(f.Type))
            .ToList();

        // Примитив («Деньги» на базе числа) — колонка своей базы: иначе сумма пришла бы текстом, с
        // «содержит» вместо «больше», и итог G1c посчитал бы строки вместо суммы (ревью PR #1130).
        var primitiveIds = fields.Where(f => f.Type == "primitive" && f.TypeId is not null)
            .Select(f => f.TypeId!.Value).Distinct().ToList();
        var bases = primitiveIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.PrimitiveTypes.AsNoTracking().Where(p => primitiveIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.BaseType, ct);

        columns.AddRange(fields.Select(f =>
        {
            var kind = KindOf(f.Type == "primitive" && f.TypeId is { } id && bases.TryGetValue(id, out var b) ? b : f.Type);
            return new TableColumnDto(
                f.Key, string.IsNullOrWhiteSpace(f.Title) ? f.Key : f.Title, kind, TableOperators.For(kind), false);
        }));
        return (columns, table.RecordFieldAccess is null ? [] : schemaFields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>Системные колонки модуля — то, что лежит в его коде, без схемы заказчика.</summary>
    private static List<TableColumnDto> Declared(ModuleTable table) => [.. table.Columns
        .Select(c => new TableColumnDto(
            c.Key, c.Title, TableKinds.Name(c.Kind),
            // Колонке, чьё значение зависит от отбора, операторов не положено: по ней не отбирают.
            c.DependsOnFilter ? [] : TableOperators.For(TableKinds.Name(c.Kind)), true,
            DependsOnFilter: c.DependsOnFilter, Options: c.Options, OnDemand: c.OnDemand, Sites: c.Sites,
            Sections: c.Sections))];

    /// <summary>
    /// Запрошенные колонки в запрошенном порядке; ключ, которого нет, — колонка с причиной «поле
    /// удалено из типа». Ничего не просили — все колонки таблицы, кроме тех, что приходят только
    /// названными (<see cref="ModuleTableColumn.OnDemand" />): «все» спрашивает и набор данных, и
    /// дорогую колонку он получал бы на каждое чтение, не прося её (ревью PR #1239).
    ///
    /// <para>Пустой список — тоже «ничего не просили» (<c>?columns=,</c>): таблица без единой колонки
    /// нарушила бы главное обещание — меньше объявленного не приходит никогда (ревью PR #1130).</para>
    /// </summary>
    private static IEnumerable<TableColumnDto> Mark(List<TableColumnDto> columns, IReadOnlyList<string>? requested)
    {
        if (requested is null or { Count: 0 }) return columns.Where(c => !c.OnDemand);

        var byKey = columns.ToDictionary(c => c.Key, StringComparer.Ordinal);
        return requested.Distinct(StringComparer.Ordinal).Select(key => byKey.TryGetValue(key, out var column)
            ? column
            : new TableColumnDto(key, key, TableOperators.Text, TableOperators.For(TableOperators.Text), false,
                TableColumnReasons.Removed, TableColumnReasons.RemovedText));
    }

    /// <summary>
    /// Код недостающего права и слова причины; null — колонка открыта. При совпадении ключей сначала
    /// применяется политика схемы, затем собственное право явной колонки.
    /// </summary>
    private static (string Requires, string Hides)? Closed(
        ModuleTable table, string key, DataAccess access, ModuleTableFieldAccess? deniedField)
    {
        if (deniedField is not null) return (deniedField.Requires, deniedField.Hides);
        return table.Columns.FirstOrDefault(c => c.Key == key) is { Requires: { } requires, Hides: { } hides }
            && !access.Allows(requires) ? (requires, hides) : null;
    }

    private static IReadOnlyDictionary<string, object?> Only(IReadOnlyDictionary<string, object?> row, ISet<string> open) =>
        row.Where(p => open.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static TableDto Dto(
        ModuleTableEntry entry, IReadOnlyList<TableColumnDto> columns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string? state = null) =>
        new(entry.Address, entry.Table.Title, entry.Table.Grain, entry.Table.StaticBoundary, columns, rows, state);

    /// <summary>
    /// Строка границы выдачи применившегося исхода (ТЗ CORE-24.3; work-07) — текст с подставленным числом
    /// строек и код исхода, либо отказ.
    ///
    /// <para><b>Отказ, а не первая строка.</b> Служба, не назвавшая исход у таблицы с несколькими, — ошибка
    /// модуля, и подписать её данные первой строкой значило бы сказать менеджеру «все отчёты» там, где ему
    /// отдали четыре стройки. Тот же приём, что у набора данных (<c>SystemDataSetDeclaration.BoundaryFor</c>).</para>
    /// </summary>
    internal static (string? Text, string? Code, TableRefusal? Refusal) BoundaryOf(
        ModuleTable table, ModuleTableOutcome? outcome)
    {
        if (outcome is null)
        {
            if (table.Boundaries is [{ CountsSites: false } only]) return (only.Text, only.Code, null);
            return (null, null, Unsigned(table, table.Boundaries.Count > 1
                ? $"объявлено исходов отбора — {table.Boundaries.Count}, а служба строк не назвала, какой применился"
                : "граница выдачи ждёт число строек, а служба строк исхода не назвала"));
        }

        var declared = table.Boundaries.FirstOrDefault(
            b => string.Equals(b.Code, outcome.Code, StringComparison.OrdinalIgnoreCase));
        if (declared is null)
            return (null, null, Unsigned(table, $"служба строк назвала исход «{outcome.Code}», а таблица его не объявляла"));
        if (declared.CountsSites && outcome.Sites is null)
            return (null, null, Unsigned(table, $"исход «{declared.Code}» считает стройки, а служба строк их число не назвала"));
        return (declared.Render(outcome.Sites), declared.Code, null);
    }

    private static TableRefusal Unsigned(ModuleTable table, string why) => new(StatusCodes.Status409Conflict,
        $"Таблица «{table.Title}» не отдана: {why}. Данные без подписи не отдаются — человек прочитал бы " +
        "о них не то, что ему отдали.", Unsigned: true);

    /// <summary>
    /// Вид поля схемы (или базы примитива) → вид колонки. Перечисление, строка, текст — текстом: в
    /// данных у перечисления код, и отбор идёт по коду; подпись значения — дело экрана (G1e).
    /// </summary>
    private static string KindOf(string fieldType) => fieldType switch
    {
        "number" => TableOperators.Number,
        "date" => TableOperators.Date,
        "bool" or "boolean" => TableOperators.Boolean,
        _ => TableOperators.Text,
    };
}

/// <summary>Отказ таблицы — код ответа и текст для человека.</summary>
/// <param name="Unsigned">Строки прочитаны, но подписать их нечем: служба строк не назвала исход отбора
/// или назвала не тот (ТЗ CORE-24.3; work-07). Это ошибка модуля, а не ворот, — и путь набора отличает
/// её от отказа ворот, чтобы отдать причину отказом 409, а не исключением ядра.</param>
public sealed record TableRefusal(int Status, string Error, bool Unsigned = false);
