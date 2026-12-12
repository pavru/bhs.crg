using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Access;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed record ManualAssignmentRequest(Guid WorkTypeId, Guid? SectionId, decimal? PlannedVolume);
internal sealed record AssignmentDecisionRequest(decimal? PlannedVolume, bool Excluded);

internal sealed class DailyAssignmentWriter(
    WorkDbContext db, AssignmentGate gate, IModuleConstructions constructions, IModuleWorkTypes workTypes,
    IModuleEmployees employees, DailyAssignmentReader reader, ExtraAssignmentGate extraGate, IModuleClock clock)
{
    internal async Task<DailyAssignmentSourceView> ChooseSourceAsync(
        Guid site, Guid scheduleId, string seen, ModuleReader actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockSiteAsync(site, ct);
        var (source, _) = await reader.ReadScheduleAsync(actor, site, own: false, ct);
        EnsureVersion(seen, source.Version);
        if (!source.Options.Any(s => s.Id == scheduleId))
            throw new InvalidRequestException("График недоступен для этой стройки.");

        var saved = await db.DailyAssignmentSources.SingleOrDefaultAsync(s => s.ConstructionId == site, ct);
        if (saved is null)
        {
            saved = DailyAssignmentSource.Create(site, scheduleId);
            db.DailyAssignmentSources.Add(saved);
        }
        else
            saved.Change(scheduleId);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new("ready", scheduleId, scheduleId, db.VersionOf(saved), source.Options);
    }

    internal async Task<DailyAssignmentRow> CreateManualAsync(Guid site, Guid employee, DateOnly date, Guid rowId,
        ManualAssignmentRequest body, string seen, CancellationToken ct, bool extra = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var construction = await LockSiteAsync(site, ct, extra);
        var saved = await db.DailyAssignmentDecisions.SingleOrDefaultAsync(d => d.Id == rowId, ct);
        EnsureVersion(seen, saved is null ? "0" : db.VersionOf(saved));
        if (saved is not null)
            throw Changed();
        if (rowId == Guid.Empty)
            throw new InvalidRequestException("Назовите новый идентификатор ручной строки.");
        if (extra)
            await EnsureWorksAsync(employee, date, ct);
        else
            await EnsureAssignedAsync(site, employee, date, ct);
        if (body.SectionId is { } section && !construction.Sections.Any(s => s.Id == section))
            throw new InvalidRequestException("Раздел не принадлежит выбранной стройке.");
        var known = await workTypes.GetAsync([body.WorkTypeId], ct)
            ?? throw new WorkDirectoryMissingException(IModuleWorkTypes.NotSetUp);
        if (known.SingleOrDefault() is not { Archived: false, UnitId: { } unit } kind)
            throw new InvalidRequestException("Выберите действующий вид работы с единицей измерения.");

        var row = DailyAssignmentDecision.Manual(employee, site, date, kind.Id, body.SectionId, unit, kind.DisplayName, rowId, extra);
        row.Update(body.PlannedVolume, false);
        db.DailyAssignmentDecisions.Add(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_daily_assignment_decisions" })
        {
            throw Changed();
        }
        await tx.CommitAsync(ct);
        return reader.View(row);
    }

    internal async Task<DailyAssignmentRow> ChangeManualAsync(Guid site, Guid rowId,
        AssignmentDecisionRequest body, string seen, CancellationToken ct, bool extra = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockSiteAsync(site, ct, extra);
        var row = await db.DailyAssignmentDecisions.SingleOrDefaultAsync(d => d.ConstructionId == site
            && d.Id == rowId && d.ScheduleWorkId == null && d.IsExtra == extra, ct)
            ?? throw new NotFoundException("Строка задания не найдена.");
        EnsureVersion(seen, db.VersionOf(row));
        if (extra)
        {
            if (row.Excluded && !body.Excluded)
                await EnsureWorksAsync(row.EmployeeId, row.Date, ct);
            row.UpdateExtra(body.PlannedVolume, body.Excluded, clock.UtcNow());
        }
        else
            row.Update(body.PlannedVolume, body.Excluded);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return reader.View(row);
    }

    internal async Task<DailyAssignmentRow> ChangeScheduledAsync(Guid site, Guid employee, DateOnly date, Guid workId,
        AssignmentDecisionRequest body, string seen, ModuleReader actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockSiteAsync(site, ct);
        var saved = await db.DailyAssignmentDecisions.SingleOrDefaultAsync(d => d.ConstructionId == site
            && d.EmployeeId == employee && d.Date == date && d.ScheduleWorkId == workId, ct);
        EnsureVersion(seen, saved is null ? "0" : db.VersionOf(saved));
        if (saved is null)
        {
            await EnsureAssignedAsync(site, employee, date, ct);
            var (_, works) = await reader.ReadScheduleAsync(actor, site, own: false, ct);
            var work = works.FirstOrDefault(w => w.Id == workId && DailyAssignmentComposition.Eligible(w, employee, date))
                ?? throw new ConflictException("Работа больше не входит в задание. Обновите список.");
            saved = DailyAssignmentDecision.FromSchedule(employee, site, date, work);
            db.DailyAssignmentDecisions.Add(saved);
        }

        saved.Update(body.PlannedVolume, body.Excluded);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return reader.View(saved);
    }

    private async Task<ModuleConstruction> LockSiteAsync(Guid site, CancellationToken ct, bool extra = false)
    {
        await db.LockSiteAsync(site, ct);
        await db.LockDailyAssignmentsAsync(site, ct);
        if (extra)
            await extraGate.EnsureAsync(site, ct);
        else
            await gate.EnsureAsync(site, ct);
        return (await constructions.ListAsync(ct)).SingleOrDefault(s => s.Id == site)
            ?? throw new NotFoundException("Стройка не найдена.");
    }

    private async Task EnsureWorksAsync(Guid employeeId, DateOnly date, CancellationToken ct)
    {
        var employee = (await employees.GetAsync([employeeId], ct))?.SingleOrDefault()
            ?? throw new InvalidRequestException("Сотрудник не найден.");
        if (AssignmentRules.Unfit(employee, AssignmentKind.Installer, date, date) is { } reason)
            throw new InvalidRequestException($"Задание нельзя выдать: {reason}.");
    }

    private async Task EnsureAssignedAsync(Guid site, Guid employee, DateOnly day, CancellationToken ct)
    {
        var known = (await employees.GetAsync([employee], ct))?.SingleOrDefault();
        if (known is null || !await AssignmentGate.EntryAssignments(db, known, day)
            .AnyAsync(a => a.Kind == AssignmentKind.Installer && a.ConstructionId == site, ct))
            throw new InvalidRequestException("Монтажник не назначен на эту стройку на выбранную дату.");
    }

    private static void EnsureVersion(string seen, string? current)
    {
        if (seen != current)
            throw Changed();
    }

    private static ConflictException Changed() => new("Задание тем временем изменили. Обновите список.");
}
