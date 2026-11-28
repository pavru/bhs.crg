namespace BHS.CRG.Modules.Tables;

/// <summary>
/// Вид значения колонки таблицы (ТЗ CORE-33, задача G1b этапа 2, issue #1089).
///
/// <para>Колонки ТИПИЗИРОВАНЫ, а не «всё строками», как у наборов данных: от вида зависят и
/// допустимые операторы отбора, и итог. Сумма у числа, минимум и максимум у даты, количество у
/// остального — а угадывать вид по значениям значит считать «12 шт» числом (#1064).</para>
/// </summary>
public enum ModuleTableColumnKind
{
    Text,
    Number,
    Date,
    Boolean,

    /// <summary>
    /// Перечень — поле НИЖНЕГО зерна, свёрнутое в строку верхнего (ТЗ CORE-33: «поле нижнего уровня в
    /// верхнем зерне — только свёрнутым»): объекты, на которые разнесён счёт. Значение в строке —
    /// список названий.
    ///
    /// <para>Условие по такой колонке — условие ПО ДОЧЕРНЕМУ ЗЕРНУ (G1c, issue #1090): «есть часть, у
    /// которой…». «Объект равен X» находит счёт, у которого хоть одна часть легла на X; отрицание —
    /// счёт, у которого такой части нет ни одной.</para>
    /// </summary>
    List,

    /// <summary>
    /// Выбор из ЗАКРЫТОГО перечня значений (G1d, issue #1091): состояние документа, состояние оплаты.
    /// Значения перечня называет объявление колонки (<see cref="ModuleTableColumn.Options" />).
    ///
    /// <para>Отдельный вид, а не текст со списком подсказок, потому что у него другое обещание: условие
    /// со значением вне перечня — ОТКАЗ. У текста «Состояние равно Оплочен» молча ничего не находит, и
    /// опечатка выглядит как «таких счетов нет».</para>
    /// </summary>
    Choice,
}

/// <summary>
/// Насколько узко таблица отбирает строки (ТЗ CORE-24.1).
///
/// ⚠️ Это ЗЕРКАЛО <c>SystemDataSetIsolation</c> из Application — по той же причине, что
/// <see cref="ModuleSchemaLevel" />: ссылок на наши проекты в этом проекте нет вовсе. Сторож
/// (<c>ModuleTableCatalogTests</c>) сверяет состав значений по именам.
///
/// <para><see cref="Unset" /> — умолчание, и оно НЕГОДНО: иначе забытое объявление совпало бы с
/// <see cref="None" />, то есть самое широкое поведение достигалось бы молчанием.</para>
/// </summary>
public enum ModuleTableIsolation
{
    Unset = 0,

    /// <summary>Кому открыта таблица, тот видит все строки.</summary>
    None,

    /// <summary>Строки отбираются по правам спрашивающего.</summary>
    PerUser,
}

/// <summary>
/// Колонка таблицы, которую объявляет модуль: системная — её значение кладёт код модуля.
/// </summary>
/// <param name="Key">Ключ колонки. Совпадает с ключом поля типа, если колонка за ним стоит: тогда поле
/// схемы второй раз не предлагается.</param>
/// <param name="Title">Заголовок для человека.</param>
/// <param name="Kind">Вид значения — от него зависят операторы отбора и итог.</param>
/// <param name="Requires">Ключ доступа, без которого колонка приходит пустой и с причиной, — право
/// или код модуля. null — колонке хватает ключа таблицы.
///
/// <para>⚠️ Колонка без права НЕ исчезает из ответа (ТЗ CORE-33): исчезнувшая читается как поломка, а
/// три разных отсутствия — «нет права», «поля нет в типе», «модуль выключен» — на экране стали бы
/// одним дефисом.</para></param>
/// <param name="Hides">Что именно закрыто — словами модуля, для причины «нет права на …»: «суммы».
/// Обязано стоять вместе с <paramref name="Requires" />: ядро на его месте сочинило бы безликое «нет
/// права», и человек не узнал бы, какого права ему не хватает.</param>
/// <param name="DependsOnFilter">Значение колонки зависит от САМОГО ОТБОРА (ТЗ CORE-33: «отбор по
/// стройке меняет смысл суммы, и интерфейс это говорит»): сумма счёта под отбором по стройке — доля по
/// разноске. Что колонка значит под данным отбором, служба строк говорит подписью
/// (<see cref="ModuleTablePage.Notes" />).
///
/// <para>⚠️ По такой колонке ядро не отбирает и не сортирует, и в набор данных она не едет. Условие
/// «сумма больше миллиона» меняло бы смысл вместе с соседним условием — молча; а набор отбирает строки
/// сам, уже после чтения, и доля в нём посчиталась бы без отбора: полной суммой под именем доли.</para></param>
/// <param name="Options">Значения закрытого перечня — у колонки вида <see cref="ModuleTableColumnKind.Choice" />
/// и только у неё, в порядке показа. Те же слова, что стоят в клетках: по ним идёт отбор, и их же
/// предлагает экран.</param>
/// <param name="OnDemand">Колонка приходит, только когда её НАЗВАЛИ: в запросе без списка колонок
/// («все колонки») её нет, и в набор данных она не едет (issue #1186). Для колонки, значение которой
/// дорого, — за ним идёт опрос ядра по всем ссылкам модуля. Без этого признака «не считать, пока не
/// спросили» не держится: набор данных читает таблицу без списка колонок, то есть спрашивает все.
/// Отбирать и сортировать по ней можно, как по любой.</param>
/// <param name="Sites">В клетках колонки — названия строек справочника ядра (может быть, вперемешку с
/// другими объектами: у счёта в «Объекте» стоят и статьи вне строек). По такой колонке экран
/// ПРЕДЛАГАЕТ отбор «стройки, которые человек выбрал» — условием «из списка» по названиям, которое
/// ставит сам человек (issue #1223). Ядро этим признаком не отбирает ничего: это подсказка экрану, а
/// не правило выдачи.</param>
/// <param name="Sections">В клетках колонки — разделы справочника ядра в подписи «стройка / раздел» (и
/// «стройка / без раздела»). По такой колонке экран ПОДСКАЗЫВАЕТ значение условия из справочника и
/// помечает название, которого в нём нет. Как и <paramref name="Sites" />, это подсказка экрану, а не
/// правило выдачи: ядро этим признаком не отбирает ничего.</param>
public sealed record ModuleTableColumn(
    string Key,
    string Title,
    ModuleTableColumnKind Kind,
    string? Requires = null,
    string? Hides = null,
    bool DependsOnFilter = false,
    IReadOnlyList<string>? Options = null,
    bool OnDemand = false,
    bool Sites = false,
    bool Sections = false);

/// <summary>
/// Табличный источник, который объявляет модуль (ТЗ CORE-33, CORE-24; задача G1b, issue #1089).
///
/// <para><b>Одно объявление — два потребителя</b>: экран (табличное представление) и набор данных.
/// Иначе появились бы две таблицы «Счета» с разным составом колонок, и каждая была бы права по-своему.
/// Ядро общего запроса по произвольным данным НЕ пишет: строки отбирает служба модуля
/// (<see cref="Reader" />), иначе таблица стала бы вторым обходом изоляции.</para>
///
/// <para><b>Параметр доступа обязателен.</b> Таблица без него не регистрируется — приложение не
/// стартует и называет таблицу (<see cref="ModuleTableCatalog" />). Отказ на первом чтении пришёл бы
/// пользователю пятисотым ответом, а приложение считалось бы поднявшимся.</para>
/// </summary>
/// <param name="Code">Код таблицы внутри модуля: <c>invoices</c>. Полный адрес — <c>costs.invoices</c>.</param>
/// <param name="Title">Название для человека: «Счета на оплату».</param>
/// <param name="Grain">Зерно — что считается строкой, словами модуля: «счёт», «строка счёта», «часть
/// разноски». Зерно не меняется: поле нижнего уровня в верхнем зерне бывает только свёрнутым.</param>
/// <param name="Requires">Ключ доступа к таблице — право или код модуля. Обязателен.</param>
/// <param name="Isolation">Вид отбора строк — обязан быть выбран, см. <see cref="ModuleTableIsolation" />.</param>
/// <param name="Boundaries">Граница выдачи (ТЗ CORE-24.3) — словами модуля, что именно отдаёт таблица и
/// кому: строка на КАЖДЫЙ исход отбора (<see cref="ModuleTableBoundary" />). Таблице без выбора хватает
/// одной (<see cref="ModuleTableBoundary.Only" />), и служба строк исход тогда может не называть; у таблицы
/// с несколькими — обязана (<see cref="ModuleTablePage.Outcome" />), иначе чтение отказывает.</param>
/// <param name="Columns">Системные колонки в порядке показа.</param>
/// <param name="Reader">Служба модуля, отбирающая строки: реализует <see cref="IModuleTableRows" /> и
/// зарегистрирована модулем в <c>RegisterServices</c>. Объявленная таблица без зарегистрированной
/// службы — отказ при старте, как схема без контекста.</param>
/// <param name="RecordType">Код типа записи, чьи поля схемы тоже доступны колонками (поля, которые
/// заказчик дописал в тип). null — таблица живёт одними системными колонками.
///
/// <para>⚠️ Названный тип означает, что строка таблицы и ЕСТЬ запись этого типа — иначе её полям
/// нечего делать в колонках. Поэтому ключ строки (<see cref="ModuleTablePage.Keys" />) у такой таблицы
/// — идентификатор записи: по коду типа и ключу экран ведёт из строки в форму записи (G4, issue
/// #1097). Таблица другого зерна («строка счёта») тип записи не называет.</para></param>
/// <param name="Views">Готовые представления таблицы — её настройки, которые поставляет модуль
/// (<see cref="ModuleTableView" />): «Реестр счетов» у таблицы счетов. null — готовых нет, и таблица
/// открывается всеми колонками в порядке объявления.</param>
/// <param name="Breakdown">Расшифровка строки — её нижнее зерно в боковой панели
/// (<see cref="ModuleTableBreakdown" />): «Разноска» у счёта. null — строка не расшифровывается.</param>
/// <param name="Shortcuts">Готовые отборы таблицы — условия, которые модуль предлагает поставить одним
/// нажатием, с числом строк под каждым (<see cref="ModuleTableShortcut" />). null — готовых нет.</param>
/// <param name="MissingRowIsNotFound">Пустой результат при чтении по ключу возвращается как 404.</param>
/// <param name="RecordFieldAccess">Общее право полей эффективной схемы записи. Явная колонка с
/// совпадающим ключом также требует это право.</param>
public sealed record ModuleTable(
    string Code,
    string Title,
    string Grain,
    string Requires,
    ModuleTableIsolation Isolation,
    IReadOnlyList<ModuleTableBoundary> Boundaries,
    IReadOnlyList<ModuleTableColumn> Columns,
    Type Reader,
    string? RecordType = null,
    IReadOnlyList<ModuleTableView>? Views = null,
    ModuleTableBreakdown? Breakdown = null,
    IReadOnlyList<ModuleTableShortcut>? Shortcuts = null,
    bool MissingRowIsNotFound = false,
    ModuleTableFieldAccess? RecordFieldAccess = null)
{
    /// <summary>Полный адрес таблицы: <c>модуль.таблица</c>.</summary>
    public static string Address(string module, string code) => $"{module}.{code}";

    /// <summary>Что не так с объявлением; null — годно. Собирает ВСЁ, а не первое.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Code)) problems.Add("не назван код таблицы");
        if (string.IsNullOrWhiteSpace(Title)) problems.Add("нет названия для человека");
        if (string.IsNullOrWhiteSpace(Grain)) problems.Add("не названо зерно — что считается строкой");
        if (string.IsNullOrWhiteSpace(Requires))
            problems.Add("не назван параметр доступа (право или код модуля): без него таблица отдавала бы " +
                         "строки всем, кто вошёл");
        if (Isolation == ModuleTableIsolation.Unset) problems.Add("не объявлен вид отбора строк");
        if (RecordFieldAccess is { } fieldAccess)
        {
            if (string.IsNullOrWhiteSpace(RecordType)) problems.Add("для политики полей не указан тип записи");
            if (string.IsNullOrWhiteSpace(fieldAccess.Requires)) problems.Add("для политики полей не указано право");
            if (string.IsNullOrWhiteSpace(fieldAccess.Hides)) problems.Add("для политики полей не указана причина недоступности");
        }
        BoundaryProblems(problems);
        // null у ссылочных полей — тоже негодное объявление, а не NullReferenceException без имени
        // таблицы: модуль может собираться без проверки nullable (ревью PR #1130).
        if (Reader is null) problems.Add("не названа служба строк");
        else if (!typeof(IModuleTableRows).IsAssignableFrom(Reader))
            problems.Add($"служба строк «{Reader.Name}» не реализует {nameof(IModuleTableRows)}");
        if (Columns is null)
        {
            problems.Add("не объявлено ни одной колонки");
            return problems;
        }
        if (Columns.Count == 0) problems.Add("не объявлено ни одной колонки");

        foreach (var key in Columns.Where(c => c is not null).GroupBy(c => c.Key, StringComparer.Ordinal).Where(g => g.Count() > 1))
            problems.Add($"колонка «{key.Key}» объявлена дважды");

        foreach (var column in Columns)
        {
            if (column is null) { problems.Add("в списке колонок пустое место"); continue; }
            if (string.IsNullOrWhiteSpace(column.Key) || string.IsNullOrWhiteSpace(column.Title))
                problems.Add("у колонки нет ключа или заголовка");
            if (!Enum.IsDefined(column.Kind))
                problems.Add($"у колонки «{column.Key}» неизвестный вид значения");
            if (string.IsNullOrWhiteSpace(column.Requires) != string.IsNullOrWhiteSpace(column.Hides))
                problems.Add($"у колонки «{column.Key}» право и то, что оно закрывает, названы не вместе: " +
                             "без второго отказ сказал бы «нет права» и не сказал бы, на что");

            // Перечень и вид «выбор» — только вместе. Выбор без перечня отвергал бы любое значение, а
            // перечень у текста никто бы не проверял: экран предложил бы список, а отбор принял бы и
            // то, чего в нём нет.
            var options = column.Options ?? [];
            if (column.Kind == ModuleTableColumnKind.Choice && options.Count == 0)
                problems.Add($"у колонки-выбора «{column.Key}» не назван перечень значений");
            if (column.Kind != ModuleTableColumnKind.Choice && column.Options is not null)
                problems.Add($"у колонки «{column.Key}» назван перечень значений, а вид у неё — не «выбор»");
            if (options.Any(string.IsNullOrWhiteSpace))
                problems.Add($"в перечне колонки «{column.Key}» есть пустое значение");
            if (options.Distinct(StringComparer.Ordinal).Count() != options.Count)
                problems.Add($"в перечне колонки «{column.Key}» значение названо дважды");
        }

        // Представления — после колонок: они на колонки ссылаются, и негодная колонка названа выше.
        foreach (var view in Views ?? [])
        {
            if (view is null) { problems.Add("в списке представлений пустое место"); continue; }
            problems.AddRange(view.Problems(Columns));
        }
        foreach (var twice in (Views ?? []).Where(v => v is not null)
                     .GroupBy(v => v.Code, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"представление «{twice.Key}» объявлено дважды");

        if (Breakdown is not null) problems.AddRange(Breakdown.Problems(Columns));

        foreach (var shortcut in Shortcuts ?? [])
        {
            if (shortcut is null) { problems.Add("в списке готовых отборов пустое место"); continue; }
            problems.AddRange(shortcut.Problems(Columns));
        }
        foreach (var twice in (Shortcuts ?? []).Where(s => s?.Code is not null)
                     .GroupBy(s => s.Code, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"готовый отбор «{twice.Key}» объявлен дважды");

        return problems;
    }

    /// <summary>
    /// Граница выдачи: хотя бы одна строка, у каждой код и текст, коды различны. Два исхода одного кода
    /// служба строк различить не может — и подпись досталась бы первому из них наугад.
    /// </summary>
    private void BoundaryProblems(List<string> problems)
    {
        if (Boundaries is null or { Count: 0 })
        {
            problems.Add("нет текста границы выдачи — ни одной строки о том, что именно таблица отдаёт");
            return;
        }
        foreach (var boundary in Boundaries)
        {
            if (boundary is null) { problems.Add("в границе выдачи пустое место"); continue; }
            if (string.IsNullOrWhiteSpace(boundary.Code)) problems.Add("у строки границы выдачи не назван код исхода");
            if (string.IsNullOrWhiteSpace(boundary.Text))
                problems.Add($"у исхода «{boundary.Code}» нет текста границы выдачи");
        }
        foreach (var twice in Boundaries.Where(b => !string.IsNullOrWhiteSpace(b?.Code))
                     .GroupBy(b => b.Code, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"исход «{twice.Key}» границы выдачи объявлен дважды");
    }

    /// <summary>
    /// Граница, которую можно назвать БЕЗ строк — в описании таблицы: только если она одна и числа строек
    /// не просит. Иначе исход известен лишь по ответу службы строк, и угаданная подпись была бы хуже пустой.
    /// </summary>
    public string? StaticBoundary => Boundaries is [{ CountsSites: false } only] ? only.Text : null;
}

/// <summary>Объявленное право полей схемы и то, что оно закрывает.</summary>
public sealed record ModuleTableFieldAccess(string Requires, string Hides);
