using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Endpoints;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Modules.Plan.Matching;

/// <summary>Выбор сметчика: вид работы, единица классификатора (не названа — единица вида работы) и
/// коэффициент (не назван — предложенный единицами).</summary>
public sealed record RateChoice(Guid WorkTypeId, Guid? UnitId, decimal? Factor);

/// <summary>Чем сопоставили: обе единицы и коэффициент между ними — ответ называет их, чтобы ошибка «в сто
/// раз» была видна сразу (Risks design <c>plan-08</c>).</summary>
public sealed record MatchUnits(string? SourceUnit, string? Unit, decimal? Factor);

/// <summary>Строка раздела, которую массовое сопоставление не тронуло, — и почему.</summary>
/// <param name="Reason"><c>alreadyMatched</c> — уже сопоставлена; <c>differentUnit</c> — единица расценки не та,
/// к которой назван коэффициент; <c>material</c> — строка-материал, вида работы ей не нужно (D2 <c>plan-31</c>).</param>
public sealed record SkippedRow(Guid RowId, int Order, string Reason, string Text)
{
    public const string AlreadyMatched = "alreadyMatched";
    public const string DifferentUnit = "differentUnit";
    public const string Material = "material";
    public const string ExplicitRequired = "explicitRequired";
}

public sealed record RowMatchOutcome(MatchUnits Units, MatchMemory Memory);

public sealed record SectionMatchOutcome(int Matched, IReadOnlyList<SkippedRow> Skipped, MatchUnits Units, MatchMemory Memory);

/// <summary>
/// Сопоставление строк редакции с видом работы (change <c>plan-08-matching</c>, ТЗ PLAN-6.1, PLAN-4, PLAN-5,
/// D7, D8 зонтика): по строке и массово — разделом ЛСР.
///
/// <list type="number">
///   <item>вид работы и единица — новые ссылки: на месте и не в архиве (ТЗ CORE-34.4);</item>
///   <item>позиция перечня — портом «найди или создай» (<c>plan-04</c>) ДО записи строк: повтор безопасен,
///   а позиция без держателя — допустимое состояние;</item>
///   <item>строки и отметка редакции — одной фиксацией: версия редакции сдвигается, и вторая вкладка получит
///   409, а не молча поверх;</item>
///   <item>запоминание — после, вне транзакции строк (<see cref="RateMatching.RememberSafelyAsync" />).</item>
/// </list>
///
/// <para><b>Зафиксированная редакция</b> (решение В-6 (а)): несопоставленную строку сопоставить можно — это не
/// меняет ни объёмов, ни цен производной; пересопоставить сопоставленную или снять сопоставление — 409 с
/// названием производной и путём «новая редакция».</para>
/// </summary>
public sealed class RowMatching(
    PlanDbContext db, IModuleWorkTypes workTypes, IModuleUnits units, IModulePlanItems planItems, IModuleUser user,
    IModuleActivityLog log, ILogger<RowMatching> logger, IModuleCatalogReferenceGuard guard)
{
    /// <summary>Отказ виду работы для строки-материала (D2 <c>plan-31</c>) — и путь, которым её сопоставляют.</summary>
    public const string NotWork =
        "Это материал, а не работа: вида работы строке не нужно, в план она не входит. Сопоставьте её материал с " +
        "номенклатурой.";

    /// <summary>Сопоставить строку; <paramref name="choices" /> = <c>null</c> — снять сопоставление.</summary>
    public async Task<RowMatchOutcome> MatchRowAsync(
        EstimateRevision revision, EstimateRow row, IReadOnlyList<WorkAssignmentChoice>? choices,
        bool remember, string? previewFingerprint, CancellationToken ct)
    {
        if (choices is not null && previewFingerprint is not null)
            return await MatchConfirmedAsync(revision, row, choices, remember, previewFingerprint, ct);

        var previous = await WorkAssignmentSet.ReadAsync(db, row.Id, ct);
        if (choices is null)
        {
            if (row.Bare && previous.Count == 0) return new(Units(row, null), MatchMemory.Nothing);
            if (!row.Unmatched || previous.Count > 0) revision.EnsureEditable("Снять сопоставление строки");
            db.EstimateWorkAssignments.RemoveRange(previous);
            row.Unmatch();
            revision.RowsMatched(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(ct);
            var unmatchedIn = await db.Estimates.FirstAsync(e => e.Id == revision.EstimateId, ct);
            await log.RecordAsync(EstimateActions.Unmatched, unmatchedIn.Id.ToString(), EstimateActions.Label(unmatchedIn),
                before: $"редакция {revision.Number}, строка {row.Order}", ct: ct);
            return new(Units(row, null), MatchMemory.Nothing);
        }

        var prepared = await PrepareRowAsync(revision, row, choices, previous, ct);
        Estimate? changed = null;
        if (prepared.Changed)
        {
            await using var held = await HoldAsync(prepared.Assignments, ct);
            changed = await SaveRowAsync(revision, row, previous, prepared.Assignments, ct);
        }
        return await FinishRowAsync(revision, row, prepared.Assignments, changed, remember, ct);
    }

    internal async Task<RowMatchPreview> PreviewRowAsync(EstimateRevision revision, EstimateRow row,
        IReadOnlyList<WorkAssignmentChoice> choices, CancellationToken ct)
    {
        var previous = await WorkAssignmentSet.ReadAsync(db, row.Id, ct);
        var prepared = await PrepareRowAsync(revision, row, choices, previous, ct);
        return RowMatchPreview.Of(db.VersionOf(revision), row, choices, prepared.Assignments);
    }

    private async Task<RowMatchOutcome> MatchConfirmedAsync(EstimateRevision revision, EstimateRow row,
        IReadOnlyList<WorkAssignmentChoice> choices, bool remember, string fingerprint, CancellationToken ct)
    {
        var version = db.VersionOf(revision);
        var ids = await ReferencesAsync(choices, ct);
        await using var held = await guard.HoldActiveAsync(ids, ct) ?? throw PreviewChanged();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockRevisionAsync(revision.Id, ct);
        await db.Entry(revision).ReloadAsync(ct);
        if (db.Entry(revision).State == EntityState.Detached || version != db.VersionOf(revision))
            throw new ConflictException("Редакцию тем временем изменили — перечитайте редакцию.");
        await db.Entry(row).ReloadAsync(ct);
        if (db.Entry(row).State == EntityState.Detached) throw PreviewChanged();

        var previous = await WorkAssignmentSet.ReadAsync(db, row.Id, ct);
        (List<ResolvedWorkAssignment> Assignments, bool Changed) prepared;
        try
        {
            prepared = await PrepareRowAsync(revision, row, choices, previous, ct);
        }
        catch (InvalidRequestException)
        {
            throw PreviewChanged();
        }

        if (!prepared.Assignments.All(x => ids.Contains(x.WorkType.Id) && ids.Contains(x.Unit.Id))
            || RowMatchPreview.Of(version, row, choices, prepared.Assignments).PreviewFingerprint != fingerprint)
            throw PreviewChanged();

        // Для неизменившегося набора удерживаем версию до завершения записи шаблона.
        if (!prepared.Changed)
        {
            var outcome = await FinishRowAsync(revision, row, prepared.Assignments, null, remember, ct);
            await transaction.CommitAsync(ct);
            return outcome;
        }

        var estimate = await SaveRowAsync(revision, row, previous, prepared.Assignments, ct);
        await transaction.CommitAsync(ct);
        return await FinishRowAsync(revision, row, prepared.Assignments, estimate, remember, ct);
    }

    private async Task<HashSet<Guid>> ReferencesAsync(IReadOnlyList<WorkAssignmentChoice> choices, CancellationToken ct)
    {
        try
        {
            var references = await ResolveClassifiersAsync(
                choices.Select(x => new RateChoice(x.WorkTypeId, x.UnitId, x.Factor)).ToArray(), ct);
            return references.SelectMany(x => new[] { x.WorkType.Id, x.Unit.Id }).ToHashSet();
        }
        catch (InvalidRequestException)
        {
            throw PreviewChanged();
        }
    }

    private static ConflictException PreviewChanged() =>
        new("Данные сопоставления изменились после предпросмотра. Перечитайте данные и проверьте итог.");

    private async Task<(List<ResolvedWorkAssignment> Assignments, bool Changed)> PrepareRowAsync(
        EstimateRevision revision, EstimateRow row, IReadOnlyList<WorkAssignmentChoice> choices,
        IReadOnlyList<EstimateWorkAssignment> previous, CancellationToken ct)
    {
        if (row.IsMaterial) throw new InvalidRequestException(NotWork);
        var resolved = await ResolveAssignmentsAsync(choices, row.SourceUnit, calculateFactor: true, ct);
        if (resolved.FirstOrDefault(x => x.Mode == AssignmentVolumeMode.Explicit && x.ExplicitVolume is null) is { } incomplete)
            throw new AssignmentInputException(incomplete.WorkType.Id, "Укажите явный объём каждого назначения. Ноль можно ввести явно.");

        var changed = !WorkAssignmentSet.Same(row, previous, resolved);
        if (changed && revision.Frozen && (!row.Unmatched
            || previous.Count > 0 && !WorkAssignmentSet.CompletesSavedSet(previous, resolved)))
            revision.EnsureEditable("Пересопоставить строку");

        foreach (var choice in resolved)
        {
            try { choice.Quantity(row.SourceVolume); }
            catch (InvalidRequestException error)
            {
                throw new AssignmentInputException(choice.WorkType.Id,
                    Refusals.TextOr(error, "Не удалось рассчитать объём назначения."), inner: error);
            }
        }
        return (resolved, changed);
    }

    private async Task<Estimate> SaveRowAsync(EstimateRevision revision, EstimateRow row,
        IReadOnlyList<EstimateWorkAssignment> previous, IReadOnlyList<ResolvedWorkAssignment> resolved, CancellationToken ct)
    {
        var estimate = await db.Estimates.FirstAsync(e => e.Id == revision.EstimateId, ct);
        var items = await PlanItemsAsync(estimate, resolved, ct);
        WorkAssignmentSet.Replace(db, row, previous, resolved, items);
        revision.RowsMatched(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        return estimate;
    }

    private async Task<RowMatchOutcome> FinishRowAsync(EstimateRevision revision, EstimateRow row,
        IReadOnlyList<ResolvedWorkAssignment> resolved, Estimate? changed, bool remember, CancellationToken ct)
    {
        var primary = resolved.Single(x => x.IsPrimary);
        if (changed is not null)
            await log.RecordAsync(EstimateActions.Matched, changed.Id.ToString(), EstimateActions.Label(changed),
                after: $"редакция {revision.Number}, строка {row.Order}: назначений {resolved.Count}, основной — {primary.WorkType.DisplayName}", ct: ct);
        var memory = remember && RateMatchKey.Of(row.RateCode, revision.NormativeBase) is { } key
            ? await RateMatching.RememberSafelyAsync(db,
                [new(key, Template(resolved, row.SourceUnit))], user, logger, ct)
            : MatchMemory.Nothing;
        return new(Units(row, primary.Unit), memory);
    }

    /// <summary>
    /// Применить набор работ к несопоставленным строкам раздела с указанной единицей расценки.
    /// Сопоставленные строки, строки другой единицы и строки с явным объёмом пропускаются с причиной.
    /// </summary>
    public async Task<SectionMatchOutcome> MatchSectionAsync(
        EstimateRevision revision, string sectionCode, IReadOnlyList<WorkAssignmentChoice> choices,
        string? sourceUnit, bool remember,
        CancellationToken ct)
    {
        var rows = await db.EstimateRows
            .Where(r => r.RevisionId == revision.Id && r.LsrSectionCode == sectionCode)
            .OrderBy(r => r.Order)
            .ToListAsync(ct);
        if (rows.Count == 0)
            throw new NotFoundException($"В редакции нет раздела ЛСР «{sectionCode}» — перечитайте строки редакции.");
        return await MatchRowsAsync(revision, rows, choices, sourceUnit, remember,
            $"раздел «{rows[0].LsrSectionName ?? sectionCode}»", ct);
    }

    /// <summary>
    /// Сопоставить выбранные строки или несколько разделов ЛСР одним действием (D9 <c>plan-31</c>): то же правило,
    /// что у раздела, — и одна фиксация на все строки: версия редакции сдвигается один раз. Строк больше
    /// <see cref="EstimateRowsEndpoints.MaxLimit" /> за раз — отказ с числом: столько не покажет и страница строк.
    /// </summary>
    /// <param name="lineIds">Строки редакции; <c>null</c> — названы разделы.</param>
    /// <param name="sections">Коды разделов ЛСР; <c>null</c> — названы строки.</param>
    public async Task<SectionMatchOutcome> MatchLinesAsync(
        EstimateRevision revision, IReadOnlyCollection<Guid>? lineIds, IReadOnlyCollection<string>? sections,
        IReadOnlyList<WorkAssignmentChoice> choices, string? sourceUnit, bool remember, CancellationToken ct)
    {
        if ((lineIds is { Count: > 0 }) == (sections is { Count: > 0 }))
            throw new InvalidRequestException(
                "Назовите либо строки («lineIds»), либо разделы ЛСР («sections») — одно из двух и не пустым.");
        // Предел — по различным строкам: одна строка, названная дважды, — одна строка.
        var ids = lineIds?.Distinct().ToList();
        if (ids is { Count: > EstimateRowsEndpoints.MaxLimit })
            throw new InvalidRequestException(TooMany(ids.Count));

        var codes = sections?.Distinct().ToList();
        var query = db.EstimateRows.Where(r => r.RevisionId == revision.Id);
        if (ids is not null)
            query = query.Where(r => ids.Contains(r.Id));
        else
        {
            // Строк разделов заранее не знать — счёт базой, чтобы отказ назвал число, не загружая строк.
            query = query.Where(r => r.LsrSectionCode != null && codes!.Contains(r.LsrSectionCode));
            var count = await query.CountAsync(ct);
            if (count > EstimateRowsEndpoints.MaxLimit) throw new InvalidRequestException(TooMany(count));
        }
        var rows = await query.OrderBy(r => r.Order).ToListAsync(ct);

        if (ids is not null && rows.Count < ids.Count)
            throw new NotFoundException(
                $"Строк нет в этой редакции: {ids.Count - rows.Count} из {ids.Count} — перечитайте строки редакции.");
        if (codes is not null && codes.Except(rows.Select(r => r.LsrSectionCode!)).ToList() is { Count: > 0 } missing)
            throw new NotFoundException(
                $"В редакции нет разделов ЛСР: {string.Join(", ", missing.Select(m => $"«{m}»"))} — перечитайте строки редакции.");

        // Без названной единицы раздел берёт единицу первой несопоставленной строки, а остальные пропускает. Для
        // выбора из нескольких разделов это значило бы целые разделы в «пропущено» при ответе 200 — отказ,
        // переодетый в результат. Поэтому единиц несколько — 400 с перечнем: назовите, к какой относится коэффициент.
        if (sourceUnit is null && UnitsOf(rows) is { Count: > 1 } several)
            throw new InvalidRequestException(
                "Несопоставленные строки — в разных единицах расценки: " +
                string.Join(", ", several.Select(u => $"«{u.Unit ?? "без единицы"}» ({u.Rows})")) +
                ". Назовите единицу («sourceUnit»), к которой относится коэффициент, — строки других единиц сопоставьте отдельно.");

        var what = ids is not null
            ? "выбранные строки"
            : $"разделы {string.Join(", ", rows.Select(r => r.LsrSectionName ?? r.LsrSectionCode).Distinct().Select(n => $"«{n}»"))}";
        return await MatchRowsAsync(revision, rows, choices, sourceUnit, remember, what, ct);
    }

    /// <summary>Единицы расценки несопоставленных строк — тем же сравнением, что у отбора строк в единице.</summary>
    private static List<(string? Unit, int Rows)> UnitsOf(IEnumerable<EstimateRow> rows)
    {
        var units = new List<(string? Unit, int Rows)>();
        foreach (var row in rows.Where(r => r.Unmatched))
        {
            var at = units.FindIndex(u => RateMatching.SameUnit(u.Unit, row.SourceUnit));
            if (at < 0) units.Add((row.SourceUnit, 1));
            else units[at] = (units[at].Unit, units[at].Rows + 1);
        }
        return units;
    }

    private static string TooMany(int count) =>
        $"За раз сопоставляется не больше {EstimateRowsEndpoints.MaxLimit} строк, а названо {count} — разбейте выбор.";

    /// <summary>Массовое сопоставление не переносит явный объём между строками.</summary>
    /// <param name="what">Что сопоставлено, для журнала: «раздел «…»», «выбранные строки».</param>
    private async Task<SectionMatchOutcome> MatchRowsAsync(
        EstimateRevision revision, List<EstimateRow> rows, IReadOnlyList<WorkAssignmentChoice> choices,
        string? sourceUnit, bool remember,
        string what, CancellationToken ct)
    {
        var estimate = await db.Estimates.FirstAsync(e => e.Id == revision.EstimateId, ct);
        var source = sourceUnit ?? rows.FirstOrDefault(r => r.Unmatched)?.SourceUnit;
        var open = rows.Where(r => r.Unmatched && RateMatching.SameUnit(r.SourceUnit, source)).ToList();
        var resolved = await ResolveAssignmentsAsync(choices, source, open.Count > 0, ct);
        var primary = resolved.Single(x => x.IsPrimary);
        var units = new MatchUnits(source, primary.Unit.Name, primary.Factor);

        var skipped = rows.Except(open).Select(r => r.IsMaterial
                ? new SkippedRow(r.Id, r.Order, SkippedRow.Material, NotWork)
                : r.Unmatched
                ? new SkippedRow(r.Id, r.Order, SkippedRow.DifferentUnit,
                    $"Единица расценки «{r.SourceUnit}», а коэффициент назван для «{source}» — сопоставьте строку отдельно.")
                : new SkippedRow(r.Id, r.Order, SkippedRow.AlreadyMatched, "Строка уже сопоставлена."))
            .ToList();
        if (open.Count == 0) return new(0, skipped, units, MatchMemory.Nothing);
        if (resolved.Any(x => x.Mode == AssignmentVolumeMode.Explicit))
        {
            skipped.AddRange(open.Select(row => new SkippedRow(row.Id, row.Order, SkippedRow.ExplicitRequired,
                "Этой строке нужен явный объём. Сопоставьте её отдельно.")));
            return new(0, skipped.OrderBy(row => row.Order).ToArray(), units, MatchMemory.Nothing);
        }

        foreach (var row in open)
            foreach (var choice in resolved)
                choice.Quantity(row.SourceVolume);
        var openIds = open.Select(row => row.Id).ToArray();
        var previous = (await db.EstimateWorkAssignments.Where(x => openIds.Contains(x.RowId)).ToListAsync(ct))
            .ToLookup(x => x.RowId);
        if (previous.Any()) revision.EnsureEditable("Заменить сохранённые назначения");
        await using (await HoldAsync(resolved, ct))
        {
            var items = await PlanItemsAsync(estimate, resolved, ct);
            foreach (var row in open) WorkAssignmentSet.Replace(db, row, [.. previous[row.Id]], resolved, items);
            revision.RowsMatched(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(ct);
        }
        await log.RecordAsync(EstimateActions.Matched, estimate.Id.ToString(), EstimateActions.Label(estimate),
            after: $"редакция {revision.Number}, {what}: строк {open.Count}, основной — {primary.WorkType.DisplayName}", ct: ct);

        var memory = remember
            ? await RateMatching.RememberSafelyAsync(db, RateMatching.Worth(open
                .Select(r => (Key: RateMatchKey.Of(r.RateCode, revision.NormativeBase), Row: r))
                .Where(x => x.Key is not null)
                .Select(x => new RateToRemember(x.Key!, Template(resolved, x.Row.SourceUnit)))), user, logger, ct)
            : MatchMemory.Nothing;
        return new(open.Count, skipped, units, memory);
    }

    /// <summary>
    /// Вид работы и единица выбора — на месте и не в архиве. Единица не названа — единица вида работы (ТЗ
    /// PLAN-6.1): «прокладка кабеля, м» и «…, шт» — разные позиции перечня (ТЗ CORE-10), и выбрать другую
    /// можно, назвав её.
    /// </summary>
    internal async Task<(ModuleWorkType WorkType, ModuleUnit Unit)> ResolveAsync(RateChoice choice, CancellationToken ct) =>
        (await ResolveClassifiersAsync([choice], ct))[0];

    internal async Task<List<ResolvedWorkAssignment>> ResolveAssignmentsAsync(IReadOnlyList<WorkAssignmentChoice> choices,
        string? sourceUnit, bool calculateFactor, CancellationToken ct)
    {
        WorkAssignmentSet.Validate(choices);
        var targets = await ResolveClassifiersAsync(choices.Select(x => new RateChoice(x.WorkTypeId, x.UnitId, x.Factor)).ToArray(), ct);
        return [.. choices.Zip(targets, (choice, target) =>
        {
            try
            {
                var mode = choice.Mode == "explicit" ? AssignmentVolumeMode.Explicit : AssignmentVolumeMode.Factor;
                if (mode == AssignmentVolumeMode.Explicit && target.Unit.Id != target.WorkType.UnitId)
                    throw new AssignmentInputException(choice.WorkTypeId, $"Явный объём задаётся в единице вида работы «{target.WorkType.DisplayName}».", catalogChanged: true);
                var factor = mode == AssignmentVolumeMode.Factor && calculateFactor
                    ? WorkAssignmentSet.Precise(RateMatching.FactorOf(choice.Factor, sourceUnit, target.Unit), "Коэффициент")
                    : choice.Factor;
                return new ResolvedWorkAssignment(target.WorkType, target.Unit, choice.IsPrimary, mode, factor, choice.Volume);
            }
            catch (InvalidRequestException error) when (error is not AssignmentInputException)
            {
                throw new AssignmentInputException(choice.WorkTypeId,
                    Refusals.TextOr(error, "Проверьте параметры расчёта назначения."), inner: error);
            }
        })];
    }

    private async Task<List<(ModuleWorkType WorkType, ModuleUnit Unit)>> ResolveClassifiersAsync(
        IReadOnlyList<RateChoice> choices, CancellationToken ct)
    {
        var types = (await workTypes.GetAsync(choices.Select(x => x.WorkTypeId).Distinct().ToArray(), ct)
            ?? throw new InvalidRequestException(IModuleWorkTypes.NotSetUp)).ToDictionary(x => x.Id);
        var requests = choices.Select(choice =>
        {
            if (!types.TryGetValue(choice.WorkTypeId, out var workType))
                throw new AssignmentInputException(choice.WorkTypeId, "Такого вида работы нет — его удалили либо это запись другого вида.", catalogChanged: true);
            if (workType.Archived)
                throw new AssignmentInputException(choice.WorkTypeId,
                    $"Вид работы «{workType.DisplayName}» в архиве — новая строка на него не сопоставляется. Выберите действующий.", catalogChanged: true);
            return (WorkType: workType, UnitId: choice.UnitId ?? workType.UnitId
                ?? throw new AssignmentInputException(choice.WorkTypeId,
                    $"У вида работы «{workType.DisplayName}» не стоит единица — назовите единицу классификатора («unitId»).", catalogChanged: true));
        }).ToArray();
        var available = (await units.GetAsync(requests.Select(x => x.UnitId).Distinct().ToArray(), ct)
            ?? throw new InvalidRequestException(IModuleUnits.NotSetUp)).ToDictionary(x => x.Id);
        return requests.Select(x =>
        {
            if (!available.TryGetValue(x.UnitId, out var unit))
                throw new AssignmentInputException(x.WorkType.Id, "Такой единицы измерения нет — её удалили либо это запись другого вида.", catalogChanged: true);
            if (unit.Archived) throw new AssignmentInputException(x.WorkType.Id, $"Единица «{unit.Name}» в архиве — выберите действующую.", catalogChanged: true);
            return (x.WorkType, unit);
        }).ToList();
    }

    private async Task<Dictionary<Guid, Guid>> PlanItemsAsync(Estimate estimate,
        IReadOnlyList<ResolvedWorkAssignment> assignments, CancellationToken ct)
    {
        var keys = assignments.Select(x => new PlanItemKey(x.WorkType.Id, estimate.ConstructionId, estimate.SectionId, x.Unit.Id)).ToArray();
        var batch = await planItems.FindOrCreateManyAsync(keys, ct);
        if (batch.Refusals.Count > 0)
            throw new InvalidRequestException($"Позиция перечня работ не заведена: {batch.Refusals[0].Reason}.");
        return batch.Items.ToDictionary(x => x.Key.WorkTypeId, x => x.Value.Id);
    }

    private static MatchUnits Units(EstimateRow row, ModuleUnit? unit) => new(row.SourceUnit, unit?.Name, row.Factor);

    private async Task<IAsyncDisposable> HoldAsync(IEnumerable<ResolvedWorkAssignment> assignments, CancellationToken ct) =>
        await guard.HoldActiveAsync([.. assignments.SelectMany(x => new[] { x.WorkType.Id, x.Unit.Id }).Distinct()], ct)
        ?? throw new ConflictException("Запись справочника тем временем удалена или отправлена в архив. Перечитайте справочник.");

    internal static RateMatchValue Template(IReadOnlyList<ResolvedWorkAssignment> assignments, string? sourceUnit)
    {
        var main = assignments.Single(x => x.IsPrimary);
        if (assignments.Count == 1 && main.Factor is { } factor)
            return new(main.WorkType.Id, main.Unit.Id, factor, sourceUnit);

        return new(main.WorkType.Id, main.Unit.Id, main.Factor ?? 1m, sourceUnit,
            [.. assignments.OrderBy(x => x.WorkType.Id)
                .Select(x => new RateMatchAssignment(x.WorkType.Id, x.Unit.Id, x.IsPrimary, x.Factor))]);
    }
}
