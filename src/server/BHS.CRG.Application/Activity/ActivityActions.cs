namespace BHS.CRG.Application.Activity;

/// <summary>Действие, которое журнал умеет записывать: код в базе и название для человека.</summary>
/// <param name="Code">Код вида <c>ядро.объект.действие</c> — он и хранится в записи.</param>
/// <param name="Title">Название на экране журнала: «Изменена роль пользователя».</param>
/// <param name="Fold">Свёртка подряд идущих записей одной цели в ряд (ТЗ CORE-28.3); <c>null</c> —
/// каждая запись стоит отдельным рядом.</param>
public sealed record ActivityAction(string Code, string Title, ActivityFold? Fold = null);

/// <summary>
/// Что журнал записывает (ТЗ CORE-28). Этап 1: состав модулей, роли и права, схемы типов.
///
/// Каталог существует не ради порядка, а вместо проверки: служба принимает
/// <see cref="ActivityAction" />, а не строку, поэтому опечатка в коде действия невыразима. Код с
/// опечаткой записался бы молча и всплыл бы на экране журнала строкой без названия — то есть тогда,
/// когда запись уже сделана и переписать её нельзя.
///
/// ⚠️ Названия читает человек, коды — база. Переименование названия безопасно, переименование КОДА
/// осиротит уже записанное: старые записи останутся со старым кодом, и <see cref="Title" /> покажет
/// его как есть. Так и задумано — переписывать прошлое журнал не умеет.
/// </summary>
public static class ActivityActions
{
    /// <summary>Заведён пользователь — вместе с ролью, то есть это и выдача прав.</summary>
    public static readonly ActivityAction UserCreated = new("core.user.created", "Заведён пользователь");

    /// <summary>Смена роли: то самое «с автором, временем и прежним значением» из issue #950.</summary>
    public static readonly ActivityAction UserRoleChanged = new("core.user.role.changed", "Изменена роль пользователя");

    /// <summary>Удалён пользователь — снятие всех прав разом.</summary>
    public static readonly ActivityAction UserDeleted = new("core.user.deleted", "Удалён пользователь");

    /// <summary>Изменена схема типа документа: состав полей, от которого зависят данные и печать.</summary>
    public static readonly ActivityAction TypeSchemaChanged = new("core.type.schema.changed", "Изменена схема типа");

    /// <summary>
    /// Тип передан другому владельцу (ТЗ CORE-30). В журнал — потому что передача меняет судьбу
    /// типа при выключении модуля: вчера он предлагался в редакторе, сегодня нет, и спросить
    /// «кто и когда» будет не у кого.
    /// </summary>
    public static readonly ActivityAction TypeOwnerChanged = new("core.type.owner.changed", "Изменён владелец типа");

    /// <summary>Изменён состав включённых модулей (ТЗ AUTH-17) — замечается при старте.</summary>
    public static readonly ActivityAction ModulesChanged = new("core.modules.changed", "Изменён состав модулей");

    public static readonly ActivityAction InstanceForked =
        new("core.instance.forked", "Создана независимая копия экземпляра");

    public static readonly ActivityAction InstanceContinued =
        new("core.instance.continued", "Восстановлена идентичность экземпляра");

    /// <summary>Заведена роль (ТЗ AUTH-5): новый набор прав, который теперь можно кому-то выдать.</summary>
    public static readonly ActivityAction RoleCreated = new("core.role.created", "Заведена роль");

    /// <summary>
    /// Изменён состав прав роли (ТЗ AUTH-5.1). Действует немедленно у ВСЕХ, кто эту роль носит, —
    /// то есть это выдача или снятие доступа сразу многим, и без записи спросить потом не у кого.
    /// </summary>
    public static readonly ActivityAction RolePermissionsChanged =
        new("core.role.permissions.changed", "Изменён состав прав роли");

    /// <summary>Переименована роль: кто и когда решил, что «Кладовщик» теперь называется иначе.</summary>
    public static readonly ActivityAction RoleRenamed = new("core.role.renamed", "Переименована роль");

    /// <summary>Удалена роль — вместе со всем, что она давала.</summary>
    public static readonly ActivityAction RoleDeleted = new("core.role.deleted", "Удалена роль");

    /// <summary>
    /// Закрыт учётный период (ТЗ CORE-35). ⚠️ Запись называет контур, даты и ЧИСЛА незавершённых
    /// документов — и ни одной суммы: журнал ядра читают по праву <c>core.audit.read</c>, а суммы
    /// счетов закрыты правом модуля. Перечень с суммами лежит в самой записи закрытия и отдаётся
    /// «Историей» по праву смотрящего (задача E1b, issue #1099; решение владельца 05.10.2026).
    /// </summary>
    public static readonly ActivityAction PeriodClosed = new("core.period.closed", "Закрыт учётный период");

    /// <summary>Отменено ошибочное закрытие периода — с причиной в записи.</summary>
    public static readonly ActivityAction PeriodReopened =
        new("core.period.reopened", "Отменено закрытие периода");

    /// <summary>
    /// Запись справочника отправлена в архив (ТЗ CORE-34.4, issue #1185): из списков выбора она
    /// пропадает у всех. Поля «кто» у записи нет нарочно — второй источник разошёлся бы с журналом
    /// на первом же восстановлении копии; значит «кто и когда» отвечает только эта запись.
    /// </summary>
    public static readonly ActivityAction RecordArchived =
        new("core.record.archived", "Запись справочника отправлена в архив");

    /// <summary>Запись справочника возвращена из архива — снова предлагается на выбор.</summary>
    public static readonly ActivityAction RecordUnarchived =
        new("core.record.unarchived", "Запись справочника возвращена из архива");

    /// <summary>
    /// Запись справочника удалена, хотя на неё ссылались данные выключенного или снятого модуля
    /// (issue #1187). «До» — кто держал и сколько, «после» — сколько ссылок потеряно. Единственный
    /// след этих потерь: часть из них не покажет потом ни один модуль.
    /// </summary>
    public static readonly ActivityAction RecordPurged =
        new("core.record.purged", "Запись справочника удалена вместе со ссылками выключенных модулей");

    public static readonly ActivityAction WorkPlanItemsPurged =
        new("core.workplanitems.purged", "Удалены позиции перечня работ записи справочника");

    /// <summary>
    /// Стройка, раздел или комплект удалены, хотя на их содержимое ссылались данные выключенного или
    /// снятого модуля (issue #1243). «До» — кто держал и сколько, «после» — сколько ссылок потеряно
    /// и что ушло вместе с уровнем.
    /// </summary>
    public static readonly ActivityAction ScopePurged =
        new("core.scope.purged", "Стройка, раздел или комплект удалены вместе со ссылками выключенных модулей");

    /// <summary>
    /// Изменена настройка модуля (issue #1070). «До» и «после» — действующие значения. В журнал —
    /// потому что настройка действует на уже записанные данные: после смены допуска суммы по
    /// стройкам меняются без единой правки счёта, и спросить «с какого дня» больше не у кого.
    /// </summary>
    public static readonly ActivityAction ModuleSettingChanged =
        new("core.settings.changed", "Изменена настройка модуля");

    /// <summary>
    /// Сменена валюта учёта (issue #1248). Суммы при смене не пересчитываются, поэтому день смены —
    /// единственный ответ на вопрос «в чём велись суммы до него».
    /// </summary>
    public static readonly ActivityAction AccountingCurrencyChanged =
        new("core.currency.changed", "Сменена валюта учёта");

    /// <summary>
    /// Позиция номенклатуры заведена коротким окном — из строки счёта (issue #1079). Обычное создание
    /// записи справочника в журнал не пишется; это пишется, потому что заводит позицию не тот, кто
    /// ведёт справочник за его формой, а тот, кто вводит счёт, — и запись ложится неполной.
    /// </summary>
    public static readonly ActivityAction NomenclatureCreated =
        new("core.nomenclature.created", "Заведена позиция номенклатуры");

    /// <summary>
    /// Общее представление таблицы заведено, изменено, снято с общих или удалено (ТЗ CORE-33,
    /// issue #1095). Личные представления в журнал не пишутся: их видит один человек. Общее меняет
    /// экран всем, у кого оно открыто или лежит в закладках, — и «кто убрал колонку» спрашивают у
    /// журнала, потому что само представление прежнего состояния не хранит.
    /// </summary>
    public static readonly ActivityAction TableViewShared =
        new("core.table.view.shared", "Заведено общее представление таблицы");

    public static readonly ActivityAction TableViewChanged =
        new("core.table.view.changed", "Изменено общее представление таблицы");

    public static readonly ActivityAction TableViewUnshared =
        new("core.table.view.unshared", "Представление таблицы снято с общих");

    public static readonly ActivityAction TableViewDeleted =
        new("core.table.view.deleted", "Удалено общее представление таблицы");

    /// <summary>
    /// Таблица выгружена в файл (ТЗ CORE-33, issue #1096). Пишется, потому что строки ушли из системы:
    /// у файла нет прав, и «кто вынес реестр счетов» иначе не спросить ни у кого. Запись называет
    /// таблицу и число строк — без сумм и без условий отбора (решение владельца 14.10.2026): журнал
    /// читают по праву ядра, а суммы и то, по чему отбирали, закрыты правом модуля.
    /// </summary>
    public static readonly ActivityAction TableExported = new("core.table.exported", "Выгружена таблица");

    /// <summary>
    /// Сотрудник связан с учётной записью (ТЗ WORK-47, change work-01). Пишется, потому что на связи
    /// стоят «свои» отчёты: кто дал учётной записи сдавать отчёты за этого человека — вопрос, который
    /// задают. Прежнее значение — имя удалённой учётной записи, если связь заменила такую.
    /// </summary>
    public static readonly ActivityAction EmployeeAccountLinked =
        new("core.employee.account.linked", "Сотрудник связан с учётной записью");

    /// <summary>Связь сотрудника с учётной записью снята; прежнее значение — имя учётной записи.</summary>
    public static readonly ActivityAction EmployeeAccountUnlinked =
        new("core.employee.account.unlinked", "Сотрудник отвязан от учётной записи");

    /// <summary>
    /// Агент вызвал меняющий инструмент MCP (ТЗ CORE-23, CORE-28, issue #1336, design D4). Одна запись на
    /// удавшийся вызов; пишет её один фильтр вызовов MCP-сервера (<c>McpToolJournal</c>), а не код
    /// инструмента — новый инструмент не может «забыть журнал». «Стало» — название инструмента, цель —
    /// первый идентификатор из аргументов. Аргументы целиком не пишутся: в них бывают данные модулей, а
    /// журнал читают по праву ядра. Не сворачивается: каждый вызов агента — отдельное действие.
    /// </summary>
    public static readonly ActivityAction McpToolCalled =
        new("core.mcp.tool.called", "Агент вызвал инструмент MCP");

    public static readonly ActivityAction OnecConnectionChanged =
        new("core.onec.connection.changed", "Изменено подключение к 1С");

    public static IReadOnlyList<ActivityAction> All =>
        [UserCreated, UserRoleChanged, UserDeleted, TypeSchemaChanged, TypeOwnerChanged, ModulesChanged,
         InstanceForked, InstanceContinued,
         RoleCreated, RolePermissionsChanged, RoleRenamed, RoleDeleted, PeriodClosed, PeriodReopened,
         RecordArchived, RecordUnarchived, RecordPurged, WorkPlanItemsPurged, ScopePurged, ModuleSettingChanged, NomenclatureCreated,
         AccountingCurrencyChanged, TableViewShared, TableViewChanged, TableViewUnshared, TableViewDeleted,
         TableExported, EmployeeAccountLinked, EmployeeAccountUnlinked, McpToolCalled, OnecConnectionChanged];

    /// <summary>
    /// Название по коду. Неизвестный код возвращается как есть: он приходит из записей, сделанных
    /// другой версией или приехавших копией, и прятать такую строку нельзя — в журнале пропуск
    /// хуже непонятного названия.
    /// </summary>
    public static string Title(string code) =>
        All.FirstOrDefault(a => a.Code == code)?.Title ?? code;
}
