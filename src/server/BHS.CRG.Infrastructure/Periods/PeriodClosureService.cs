using BHS.CRG.Application.Activity;
using BHS.CRG.Application.Periods;
using BHS.CRG.Application.Settings;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Periods;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Infrastructure.Periods;

/// <summary>
/// Закрытие учётного периода (ТЗ CORE-35; задача E1a, issue #1081).
///
/// <para><b>Гонка «запись против закрытия».</b> Модуль проверяет «период открыт» и пишет запись — и
/// между этими двумя шагами период могли закрыть: запись легла бы в закрытый месяц, не нарушив ни
/// одной проверки. Поэтому пишущий держит совещательный замок PostgreSQL разделяемым до конца своей
/// транзакции (<c>OpenPeriodWrite</c> в контрактах модулей), а закрытие и отмена берут его
/// ИСКЛЮЧИТЕЛЬНЫМ: они ждут, пока начатые записи зафиксируются, и новые ждут их.</para>
///
/// <para>⚠️ Ждёт закрытие недолго и отвечает отказом, а не тишиной: долгая транзакция модуля (импорт
/// выписки) иначе подвесила бы запрос закрытия на всё своё время, и человек нажал бы кнопку второй
/// раз.</para>
///
/// <para><b>Перечень диалога</b> (задача E1b, issue #1099) пересчитывается ПОД ЗАМКОМ закрытия и
/// ложится в саму запись. Модуль читает своим соединением, но под исключительным замком ни одной
/// записи модуля в полёте нет, а новые ждут фиксации закрытия — так что прочитанное и есть состояние на
/// момент закрытия. ⚠️ Поэтому отчёт модуля не вправе сам брать замок записи: он ждал бы собственный
/// исключительный, и повисло бы закрытие вместе со всей записью в учёт (сторож —
/// <c>ClosingReportLockTests</c>).</para>
///
/// <para>⚠️ Событие в журнале ядра СУММ модулей не несёт — контур, даты и числа незавершённых
/// документов (см. <see cref="ActivityActions.PeriodClosed" />).</para>
/// </summary>
public sealed class PeriodClosureService(
    AppDbContext db, IActivityLog journal, IActivityActor actor, IAppSettingsStore settings, TimeProvider time,
    IClosingReports reports)
    : IPeriodClosures
{
    /// <summary>Сколько закрытие ждёт начатые записи модулей, прежде чем отказать.</summary>
    private const string LockTimeout = "5s";

    public async Task<PeriodLedger> LedgerAsync(CancellationToken ct = default)
    {
        // Без перечня диалога (Report): границы спрашивает каждая запись модуля в учёт, а перечень —
        // jsonb с текстами и суммами на каждое закрытие. Читает его только «История».
        var rows = await db.PeriodClosures.AsNoTracking()
            .Select(r => new { r.Id, r.Kind, r.Contour, r.ConstructionId, r.From, r.Through, r.At, r.ById, r.ByName, r.Reason, r.CancelsId })
            .ToListAsync(ct);
        return PeriodLedger.From(rows.Select(r => PeriodClosure.Restore(
            r.Id, r.Kind, r.Contour, r.ConstructionId, r.From, r.Through, r.At, r.ById, r.ByName, r.Reason, r.CancelsId)));
    }

    public async Task<IReadOnlyList<Guid>> ConstructionsAsync(CancellationToken ct = default) =>
        await db.Constructions.AsNoTracking().OrderBy(c => c.Name).Select(c => c.Id).ToListAsync(ct);

    public Task<(Guid Id, DateTimeOffset At)?> ClosingAsync(Guid constructionId, DateOnly date, CancellationToken ct = default) =>
        ClosingOfAsync(constructionId, date, ct);

    public Task<(Guid Id, DateTimeOffset At)?> CompanyClosingAsync(DateOnly date, CancellationToken ct = default) =>
        ClosingOfAsync(null, date, ct);

    private async Task<(Guid Id, DateTimeOffset At)?> ClosingOfAsync(Guid? constructionId, DateOnly date, CancellationToken ct)
    {
        var rows = await db.PeriodClosures.AsNoTracking()
            .Where(r => r.Through >= date && (r.Contour == PeriodContourKind.Company || constructionId != null && r.ConstructionId == constructionId))
            .OrderBy(r => r.EventOrder)
            .Select(r => new PeriodClosureEvent(r.Id, r.Kind, r.CancelsId, r.At))
            .ToListAsync(ct);
        return PeriodLedger.ContinuousClosing(rows);
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct = default)
    {
        // Пояс компании, а не стройки: собственный пояс стройки (ТЗ CORE-5) здесь не учитывается —
        // решение владельца от 04.10.2026. Пояс влияет только на «сегодня», даты периодов — дни.
        var zone = await settings.GetCompanyTimeZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);
    }

    public async Task<ClosingPreview> PreviewAsync(PreviewClosing request, CancellationToken ct = default)
    {
        // Стройки нет — отказ теми же словами, что у закрытия, и сразу: иначе диалог показал бы перечень,
        // открыл кнопку, и «стройка не найдена» пришло бы только по её нажатию.
        await ContourLabelAsync(request.Contour, ct);
        var ledger = await LedgerAsync(ct);
        ledger.EnsureCanClose(request.Contour, request.From, request.Through, await TodayAsync(ct));

        var report = await CollectAsync(ledger, request.Contour, request.Through, ct);
        return new(report, report.Stamp(request.Contour, request.From, request.Through));
    }

    /// <summary>
    /// Перечень по дням, которые закрытие закрывает ВПЕРВЫЕ: со следующего после действующей границы
    /// контура — не с «С» из запроса (у первого закрытия оно справочное: всё до него закрывается тоже) — и
    /// без дней строек, закрытых своим закрытием дальше компании.
    /// </summary>
    private Task<ClosingReport> CollectAsync(PeriodLedger ledger, PeriodContour contour, DateOnly through, CancellationToken ct)
    {
        var from = ledger.ClosedThrough(contour)?.AddDays(1);
        return reports.CollectAsync(contour, from, through,
            contour.Kind == PeriodContourKind.Company ? ledger.ClosedAheadOfCompany(from) : new Dictionary<Guid, DateOnly>(), ct);
    }

    public async Task<PeriodClosure> CloseAsync(ClosePeriod request, CancellationToken ct = default)
    {
        var label = await ContourLabelAsync(request.Contour, ct);
        var today = await TodayAsync(ct);
        var who = actor.Current;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockOutWritersAsync(ct);

        var ledger = await LedgerAsync(ct);
        EnsureSeen(ledger, request.Contour, request.Seen);
        ledger.EnsureCanClose(request.Contour, request.From, request.Through, today);

        // Перечень — заново и под замком: в запись ложится состояние на момент закрытия, а не то, что
        // прислал клиент. Отпечаток сверяет его с увиденным; расхождение — это деньги, которые «останутся
        // неверными», и человек подтверждал не их.
        var report = await CollectAsync(ledger, request.Contour, request.Through, ct);
        if (!report.CanClose)
        {
            var reasons = report.Sections.SelectMany(s => s.Blocking.Where(l => l.Count != 0)
                .Select(l => $"{s.Title} — {l.Text}: {l.Unit.Text(l.Count)}"));
            throw new ConflictException("Период нельзя закрыть. " + string.Join(". ", reasons));
        }
        if (request.ReportSeen is { } seen && seen != report.Stamp(request.Contour, request.From, request.Through))
            throw new ConflictException(
                "Пока диалог был открыт, данные изменились: в период попадает уже не то, что вы видели. " +
                "Посмотрите перечень заново и закройте ещё раз.");

        var before = ledger.ClosedThrough(request.Contour);
        var row = PeriodClosure.Close(
            request.Contour, request.From, request.Through, who.Id, who.Name, request.Reason, time.GetUtcNow(),
            new ClosingReport([.. report.Sections.Select(s => s with { Blocking = [] })]))
            .WithEventOrder(checked(await LastOrderAsync(ct) + 1));
        db.PeriodClosures.Add(row);
        await db.SaveChangesAsync(ct);

        // Журнал — В ТОЙ ЖЕ транзакции (ревью PR #1189): он пишет через тот же контекст. Запись после
        // фиксации могла не случиться — оборванный запрос оставил бы закрытый период без события, а
        // повтор ответил бы «уже закрыт», и журнал молчал бы о закрытии навсегда.
        await journal.RecordAsync(ActivityActions.PeriodClosed,
            targetId: TargetId(request.Contour), targetLabel: label,
            before: Boundary(before),
            // Незавершённое — из ТОГО ЖЕ перечня, что лёг в запись, и без рублей: журнал читают по
            // одному общему праву.
            after: report.JournalText() is { } unfinished ? $"{Boundary(request.Through)}. {unfinished}" : Boundary(request.Through),
            ct: ct);
        await tx.CommitAsync(ct);
        return row;
    }

    public async Task<PeriodClosure> ReopenAsync(ReopenPeriod request, CancellationToken ct = default)
    {
        var label = await ContourLabelAsync(request.Contour, ct);
        var who = actor.Current;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockOutWritersAsync(ct);

        var ledger = await LedgerAsync(ct);
        EnsureSeen(ledger, request.Contour, request.Seen);

        var before = ledger.ClosedThrough(request.Contour);
        var row = PeriodClosure.Reopen(
            ledger.Reopenable(request.Contour), who.Id, who.Name, request.Reason, time.GetUtcNow())
            .WithEventOrder(checked(await LastOrderAsync(ct) + 1));
        db.PeriodClosures.Add(row);
        await db.SaveChangesAsync(ct);

        var after = (await LedgerAsync(ct)).ClosedThrough(request.Contour);
        await journal.RecordAsync(ActivityActions.PeriodReopened,
            targetId: TargetId(request.Contour), targetLabel: label,
            before: Boundary(before), after: $"{Boundary(after)}. Причина: {row.Reason}", ct: ct);
        await tx.CommitAsync(ct);
        return row;
    }

    public async Task<IReadOnlyList<PeriodClosure>> HistoryAsync(int take, CancellationToken ct = default) =>
        await db.PeriodClosures.AsNoTracking()
            .OrderByDescending(r => r.EventOrder)
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<PeriodClosure>> ExportAsync(CancellationToken ct = default) =>
        await db.PeriodClosures.AsNoTracking().OrderBy(r => r.EventOrder).ToListAsync(ct);

    public Task<bool> HasHistoryAsync(CancellationToken ct) =>
        db.PeriodClosures.AnyAsync(ct);

    public async Task<bool> HasHistoryForContinuationAsync(CancellationToken ct)
    {
        await LockOutWritersAsync(ct);
        return await HasHistoryAsync(ct);
    }

    public async Task<int> ImportAsync(IReadOnlyList<PeriodClosure> records, CancellationToken ct = default)
    {
        if (records.Count == 0) return 0;

        // Дописанное закрытие СДВИГАЕТ границу — значит, идёт под тем же замком, что и закрытие
        // (ревью PR #1189): иначе запись модуля, проверившая «период открыт», легла бы в период,
        // закрытый восстановлением посреди неё. Восстановление копии зовёт нас в своей транзакции;
        // вне транзакции открываем свою.
        await using var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        await LockOutWritersAsync(ct);

        var unique = records.DistinctBy(r => r.Id).ToDictionary(r => r.Id);
        var ids = unique.Keys.ToArray();
        var known = await db.PeriodClosures.Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToHashSetAsync(ct);
        var fresh = unique.Values.Where(r => !known.Contains(r.Id)).ToList();
        if (fresh.Count == 0) return 0;

        // Новая копия несёт порядок источника. Старая восстанавливает его по времени с учётом
        // причинной связи: отмена должна идти после своего закрытия даже при сдвиге часов.
        var ordered = fresh.OrderBy(r => r.EventOrder > 0).ThenBy(r => Math.Max(0, r.EventOrder))
            .ThenBy(r => r.CancelsId is { } id && unique.TryGetValue(id, out var close) && close.At > r.At ? close.At : r.At)
            .ThenBy(r => r.Kind).ThenBy(r => r.At).ThenBy(r => r.Id);
        var last = await LastOrderAsync(ct);
        db.PeriodClosures.AddRange(ordered.Select((r, index) => r.WithEventOrder(checked(last + index + 1L))));
        await db.SaveChangesAsync(ct);
        if (own is not null) await own.CommitAsync(ct);
        return fresh.Count;
    }

    // Вызывается только под исключительным замком. Транзакция удерживает его до сохранения и фиксации событий.
    private async Task<long> LastOrderAsync(CancellationToken ct) =>
        await db.PeriodClosures.MaxAsync(r => (long?)r.EventOrder, ct) ?? 0;

    /// <summary>
    /// Исключительный замок до конца транзакции. Вне транзакции он снялся бы тем же запросом и не
    /// защитил бы ничего — поэтому вызывается только после <c>BeginTransactionAsync</c>.
    /// </summary>
    private async Task LockOutWritersAsync(CancellationToken ct)
    {
        try
        {
            // lock_timeout — SET LOCAL: действует до конца транзакции и на соединение в пуле не уходит.
            await db.Database.ExecuteSqlRawAsync($"SET LOCAL lock_timeout = '{LockTimeout}'", ct);
            await db.Database.ExecuteSqlRawAsync(
                $"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.PeriodWrite})", ct);
            // Срок ожидания — только на этот замок: транзакция может быть чужой и долгой
            // (восстановление копии), и оставленный срок оборвал бы её на первой занятой строке.
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout TO DEFAULT", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new ConflictException(
                "Сейчас в учёт идёт запись — изменение границы периода ждёт её окончания и не дождалось. " +
                "Период не изменён. Повторите через минуту.");
        }
    }

    /// <summary>Граница, которую видел решающий, обязана быть нынешней.</summary>
    private static void EnsureSeen(PeriodLedger ledger, PeriodContour contour, DateOnly? seen)
    {
        var current = ledger.ClosedThrough(contour);
        if (current == seen) return;

        throw new ConflictException(
            $"Границу периода тем временем изменили: сейчас {Boundary(current)}. " +
            "Обновите страницу и повторите, если решение прежнее.");
    }

    /// <summary>Название контура для журнала. Заодно проверка, что стройка существует.</summary>
    private async Task<string> ContourLabelAsync(PeriodContour contour, CancellationToken ct)
    {
        if (contour.Kind == PeriodContourKind.Company) return "Компания";

        var name = await db.Constructions.Where(c => c.Id == contour.ConstructionId)
            .Select(c => c.Name).FirstOrDefaultAsync(ct);
        return name ?? throw new NotFoundException("Стройка не найдена: закрывать период нечему.");
    }

    private static string TargetId(PeriodContour contour) =>
        contour.ConstructionId?.ToString() ?? "company";

    private static string Boundary(DateOnly? through) =>
        through is { } date ? $"закрыто по {date:dd.MM.yyyy}" : "не закрыто ничего";
}
