using BHS.CRG.Domain.Activity;

namespace BHS.CRG.Application.Activity;

/// <summary>
/// Журнал действий — ОДНА служба на весь продукт (ТЗ CORE-25, CORE-28, issue #950).
///
/// Одна, а не по журналу на подсистему: как только их становится два, они расходятся в главном —
/// в том, что считается автором и что считается временем. Сводить потом два журнала с разными
/// представлениями об авторе — работа, которой не бывает конца. Поэтому журналы изменений отчёта,
/// счёта и разноски, которые появятся в модулях, пишутся сюда же.
///
/// ⚠️ Прямой доступ к набору записей есть ТОЛЬКО у реализации, и это проверяется сторожем
/// (<c>ActivityLogInventoryTests</c>). Причина не в чистоте слоёв: запись мимо службы — это запись
/// без автора и без кода действия из каталога, то есть строка, которую на экране журнала не
/// отличить от испорченной.
///
/// ⚠️ Запись делается ПОСЛЕ того, как действие удалось. Своей транзакции у журнала нет: он
/// сохраняет через тот же контекст базы, и запись, сделанная заранее, осталась бы в журнале даже
/// если само действие потом отказало. Обратная плата названа вслух: падение между действием и
/// записью теряет запись. Из двух ошибок эта — тихая потеря следа — лучше, чем громкое
/// свидетельство о том, чего не было.
///
/// ⚠️ «Тот же контекст, что и действие» — верно для действий ЯДРА и НЕВЕРНО для действий модуля
/// (задача A2a этапа 2, issue #1072). У модуля свой контекст и своя схема, общей транзакции у них с
/// ядром нет: модуль сохраняет свою запись одной транзакцией, а журнал — другой. Отсюда обязанность
/// модуля, записанная в его порту (<c>IModuleActivityLog</c>) и в базовом контексте
/// (<c>ModuleDbContext</c>): сначала своё, потом журнал. Обратный порядок оставил бы в журнале
/// свидетельство о действии, которого не произошло, — то самое «громкое свидетельство», от которого
/// правило выше и уберегает ядро.
/// </summary>
public interface IActivityLog
{
    /// <summary>
    /// Записать действие. Автора и время служба берёт сама — у вызывающего их не спрашивают, иначе
    /// автор стал бы параметром, который можно передать чужой.
    /// </summary>
    Task RecordAsync(ActivityAction action, string? targetId = null, string? targetLabel = null,
        string? before = null, string? after = null, CancellationToken ct = default);

    /// <summary>
    /// Страница журнала РЯДАМИ серий (ТЗ CORE-28.2), новые первыми — по времени первой записи ряда.
    /// <paramref name="action" /> — фильтр по коду действия, <paramref name="channel" /> — по каналу
    /// (issue #1336): у серии канал один, другой канал рвёт сессию.
    /// </summary>
    Task<IReadOnlyList<ActivityRow>> ReadAsync(int skip, int take, ActivityVisibility visible,
        string? action = null, ActivityChannel? channel = null,
        CancellationToken ct = default);

    /// <summary>Сколько РЯДОВ отвечает фильтру: экран показывает «ещё N» и не врёт о конце списка.</summary>
    Task<int> CountAsync(ActivityVisibility visible, string? action = null, ActivityChannel? channel = null,
        CancellationToken ct = default);

    /// <summary>
    /// Записи одного ряда — серии вида <paramref name="action" /> в сессии <paramref name="sessionId" />,
    /// по времени (ТЗ CORE-28.2). Пусто — и когда серии нет, и когда она скрыта от читающего: ответ не
    /// различает одно и другое. Не больше 500 первых записей — ряд знает своё число, и экран видит, что
    /// показана часть.
    /// </summary>
    Task<IReadOnlyList<ActivityRecord>> SeriesAsync(Guid sessionId, string action, ActivityVisibility visible,
        CancellationToken ct = default);

    /// <summary>Последняя запись такого действия — по ней сверяют состояние (состав модулей при старте).</summary>
    Task<ActivityRecord?> LastAsync(ActivityAction action, CancellationToken ct = default);

    /// <summary>Весь журнал для резервной копии (ТЗ CORE-28: записи в копию попадают).</summary>
    Task<IReadOnlyList<ActivityRecord>> ExportAsync(CancellationToken ct = default);

    /// <summary>
    /// Принять записи из резервной копии — со своим временем, автором и идентификатором. Уже
    /// известные идентификаторы пропускаются: восстановление копии на работающий экземпляр не
    /// должно удваивать его собственную историю. Возвращает число добавленных.
    ///
    /// Восстановление, как и доставка уже сохранённого события, отделено от обычного
    /// <see cref="RecordAsync" />: данные записываются с исходным автором и временем.
    /// </summary>
    Task<int> ImportAsync(IReadOnlyList<ActivityRecord> records, CancellationToken ct = default);
}

public sealed record ActivityPreviousValue(string? Value);

/// <summary>Поиск исходного значения единственного события с заданными действием, целью и итогом.</summary>
public interface IActivityHistory
{
    Task<ActivityPreviousValue?> PreviousValueAsync(ActivityAction action, string targetId,
        string after, DateTimeOffset since, CancellationToken ct);
}
