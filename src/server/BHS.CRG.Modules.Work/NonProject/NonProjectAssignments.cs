using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.NonProject;

internal sealed record NonProjectAssignmentInput(
    Guid EmployeeId, DateOnly Date, Guid? WorkTypeId, string? Description,
    Guid? ConstructionId = null, Guid? SectionId = null, Guid? UnitId = null);

internal sealed record NonProjectAssignmentReplacement(Guid Id, NonProjectAssignmentInput Assignment);

internal sealed record NonProjectAssignmentView(
    Guid Id, Guid EmployeeId, DateOnly Date, Guid? WorkTypeId, Guid? UnitId, string Name, bool Cancelled,
    string Version, Guid? ReplacedById, int AcceptedFacts, decimal? AcceptedVolume, string? EmployeeName, string? UnitName);

internal sealed class NonProjectAssignments(
    WorkDbContext db, ReportReads reports, IModuleUser user, IModuleEmployees employees,
    IModuleWorkTypes workTypes, IModuleUnits units, IModuleClock clock)
{
    internal async Task<NonProjectAssignmentView[]> OfficeAsync(DateOnly date, CancellationToken ct)
    {
        var rows = await ManageableAsync(ct);
        return await ViewsAsync(await rows.Where(a => a.Date == date)
            .OrderBy(a => a.Name).ThenBy(a => a.Id).ToArrayAsync(ct), ct);
    }

    internal Task<DailyAssignmentDecision[]> OwnRowsAsync(Guid employeeId, DateOnly? date, CancellationToken ct, bool tracking = true)
    {
        var query = db.DailyAssignmentDecisions.Where(a => a.IsNonProject && a.EmployeeId == employeeId);
        if (!tracking) query = query.AsNoTracking();
        if (date is { } day) query = query.Where(a => a.Date == day);
        return query.OrderBy(a => a.Date).ThenBy(a => a.Name).ThenBy(a => a.Id).ToArrayAsync(ct);
    }

    internal IQueryable<DailyAssignmentDecision> ForReport(Guid employeeId, DateOnly date, Guid[] assignmentIds) =>
        db.DailyAssignmentDecisions.AsNoTracking().Where(a => a.IsNonProject &&
            a.EmployeeId == employeeId && a.Date == date && assignmentIds.Contains(a.Id));

    internal async Task<Guid[]> ActiveForReportAsync(Guid employeeId, DateOnly date, Guid[] assignmentIds, CancellationToken ct) =>
        await ForReport(employeeId, date, assignmentIds).Where(a => !a.Excluded).Select(a => a.Id).ToArrayAsync(ct);

    internal async Task<NonProjectAssignmentView[]> OwnAsync(Guid employeeId, DateOnly date, CancellationToken ct) =>
        await ViewsAsync(await OwnRowsAsync(employeeId, date, ct), ct);

    internal async Task<NonProjectAssignmentView> IssueAsync(
        Guid id, NonProjectAssignmentInput input, string seen, CancellationToken ct)
    {
        if (seen != "0") throw Changed();
        EnsureId(id);
        var owner = Author();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(id, ct);
        if (await db.DailyAssignmentDecisions.FindAsync([id], ct) is { } existing)
        {
            if (existing.IssuedByUserId == owner && Matches(existing, input))
                return (await ViewsAsync([existing], ct))[0];
            throw Changed();
        }
        var issued = await BuildAsync(id, owner, input, ct);
        db.DailyAssignmentDecisions.Add(issued);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await ViewsAsync([issued], ct))[0];
    }

    internal async Task<NonProjectAssignmentView> CancelAsync(Guid id, string seen, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(id, ct);
        var row = await ManagedAsync(id, ct);
        EnsureVersion(row, seen);
        row.UpdateExtra(volume: null, cancelled: true, clock.UtcNow());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await ViewsAsync([row], ct))[0];
    }

    internal async Task<NonProjectAssignmentView> ReplaceAsync(
        Guid id, NonProjectAssignmentReplacement body, string seen, CancellationToken ct)
    {
        EnsureId(body.Id);
        if (id == body.Id) throw new InvalidRequestException("Для нового задания нужен отдельный идентификатор.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var key in new[] { id, body.Id }.Order())
            await LockAsync(key, ct);

        var old = await ManagedAsync(id, ct);
        var target = await db.DailyAssignmentDecisions.FindAsync([body.Id], ct);
        if (old.ReplacedById == body.Id && target is { } saved && saved.IssuedByUserId == Author() && Matches(saved, body.Assignment))
            return (await ViewsAsync([saved], ct))[0];
        EnsureVersion(old, seen);
        if (old.Excluded || target is not null) throw Changed();
        var replacement = await BuildAsync(body.Id, Author(), body.Assignment, ct);
        if (Matches(old, body.Assignment) && old.UnitId == replacement.UnitId)
            throw new InvalidRequestException("Для перевыдачи измените сотрудника, дату или работу.");
        old.ReplaceWith(body.Id, clock.UtcNow());
        db.DailyAssignmentDecisions.Add(replacement);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await ViewsAsync([replacement], ct))[0];
    }

    internal Task LockAsync(Guid id, CancellationToken ct)
    {
        var key = $"work.nonproject.assignment:{id}";
        return db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    private async Task<IQueryable<DailyAssignmentDecision>> ManageableAsync(CancellationToken ct)
    {
        var owner = Author();
        var rows = db.DailyAssignmentDecisions.Where(a => a.IsNonProject);
        return await user.HasAsync(WorkModule.DailyAssignmentAll, ct) ? rows : rows.Where(a => a.IssuedByUserId == owner);
    }

    private async Task<DailyAssignmentDecision> ManagedAsync(Guid id, CancellationToken ct) =>
        await (await ManageableAsync(ct)).SingleOrDefaultAsync(a => a.Id == id, ct)
        ?? throw new NotFoundException("Внепроектное задание не найдено.");

    private async Task<DailyAssignmentDecision> BuildAsync(
        Guid id, Guid owner, NonProjectAssignmentInput input, CancellationToken ct)
    {
        if (input.ConstructionId is not null || input.SectionId is not null)
            throw new InvalidRequestException("У внепроектного задания нет стройки или раздела.");
        if (input.Date == default) throw new InvalidRequestException("Укажите дату задания.");
        var employee = (await employees.GetAsync([input.EmployeeId], ct))?.SingleOrDefault()
            ?? throw new InvalidRequestException("Сотрудник не найден.");
        if (AssignmentRules.Unfit(employee, AssignmentKind.Installer, input.Date, input.Date) is { } reason)
            throw new InvalidRequestException($"Задание нельзя выдать: {reason}.");

        if (input.WorkTypeId is not { } workType)
        {
            if (input.UnitId is not null)
                throw new InvalidRequestException("У работы со свободным описанием нет единицы измерения.");
            var description = NonProjectWork.Check(null, null, input.Description)!;
            return DailyAssignmentDecision.NonProject(id, input.EmployeeId, owner, input.Date, null, null, description);
        }

        if (ReportRules.Text(input.Description) is not null)
            throw new InvalidRequestException("Укажите вид работы из справочника или свободное описание.");
        var known = await workTypes.GetAsync([workType], ct)
            ?? throw new WorkDirectoryMissingException(IModuleWorkTypes.NotSetUp);
        if (known.SingleOrDefault() is not { Archived: false, UnitId: { } unit } kind)
            throw new InvalidRequestException("Выберите действующий вид работы с единицей измерения.");
        if (input.UnitId is { } selected && selected != unit)
            throw new ConflictException("Единица вида работы изменилась. Выберите вид с текущей единицей измерения.");
        return DailyAssignmentDecision.NonProject(id, input.EmployeeId, owner, input.Date, kind.Id, unit, kind.DisplayName);
    }

    private async Task<NonProjectAssignmentView[]> ViewsAsync(DailyAssignmentDecision[] rows, CancellationToken ct)
    {
        if (rows.Length == 0) return [];
        var facts = await reports.NonProjectAssignmentFactsAsync(rows.Select(a => a.Id).ToArray(), ct);
        var ids = rows.Select(a => a.EmployeeId).Distinct().ToArray();
        var names = (await employees.GetAsync(ids, ct) ?? []).ToDictionary(x => x.Id, x => x.FullName);
        var unitIds = rows.Select(a => a.UnitId).OfType<Guid>().Distinct().ToArray();
        var unitNames = (unitIds.Length == 0 ? [] : await units.GetAsync(unitIds, ct) ?? []).ToDictionary(x => x.Id, x => x.Name);
        return rows.Select(a =>
        {
            var (count, volume) = facts.GetValueOrDefault(a.Id);
            return new NonProjectAssignmentView(a.Id, a.EmployeeId, a.Date, a.WorkTypeId, a.UnitId, a.Name, a.Excluded,
                db.VersionOf(a), a.ReplacedById, count, volume, names.GetValueOrDefault(a.EmployeeId),
                a.UnitId is { } unit ? unitNames.GetValueOrDefault(unit) : null);
        }).ToArray();
    }

    private Guid Author() => user.Id ?? throw new NotFoundException("Учётная запись не найдена.");

    private static void EnsureId(Guid id)
    {
        if (id == Guid.Empty) throw new InvalidRequestException("Укажите идентификатор задания.");
    }

    private void EnsureVersion(DailyAssignmentDecision row, string seen)
    {
        if (seen != db.VersionOf(row)) throw Changed();
    }

    private static bool Matches(DailyAssignmentDecision row, NonProjectAssignmentInput request) =>
        row.EmployeeId == request.EmployeeId && row.Date == request.Date && row.WorkTypeId == request.WorkTypeId
        && request.ConstructionId is null && request.SectionId is null
        && (request.UnitId is null || row.UnitId == request.UnitId)
        && (row.WorkTypeId is null ? row.Name == ReportRules.Text(request.Description) : ReportRules.Text(request.Description) is null);

    private static ConflictException Changed() => new("Задание тем временем изменили. Обновите список.");
}
