using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.NonProject;

internal sealed record NonProjectReportRequest(
    DateOnly Date, string? Shift, decimal? Hours, string? Note, Guid ChangeId, IReadOnlyList<NonProjectReportLineRequest>? Lines,
    DateTimeOffset? DeviceTime = null, Guid? ConstructionId = null, Guid? EmployeeId = null);

internal sealed record NonProjectReportLineRequest(
    Guid Id, Guid? WorkTypeId, Guid? UnitId, string? Description, decimal? Volume, string? Comment, Guid? DailyAssignmentId,
    string? AssignmentProof, Guid? SectionId = null, Guid? WorkPlanItemId = null, decimal? Hours = null);

internal sealed class NonProjectAssignmentCancelledException()
    : InvalidRequestException("Задание отменили. Сверьте строки отчёта перед сохранением.");

internal sealed class NonProjectReportInputs(
    ReportReads reads, IModuleWorkTypes workTypes, NonProjectAssignments assignments,
    NonProjectAssignmentProofs proofs)
{
    internal async Task<NonProjectLineValues[]> LinesAsync(
        Guid id, Guid employee, NonProjectReportRequest body, Report? report, FieldReportDelivery? delivery, CancellationToken ct)
    {
        if (body.ConstructionId is not null || body.EmployeeId is { } named && named != employee)
            throw new InvalidRequestException("У внепроектного отчёта нет стройки. Сотрудника определяет учётная запись.");
        if (body.Date == default || body.Date > DateOnly.MaxValue.AddDays(-2))
            throw new InvalidRequestException("Укажите допустимую дату начала смены.");
        var namedLines = body.Lines ?? [];
        if (namedLines.Count > 500) throw new InvalidRequestException("В отчёте не может быть больше 500 строк.");
        var ids = namedLines.Select(l => l.Id).ToArray();
        if (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new InvalidRequestException("У каждой строки должен быть свой идентификатор.");
        if ((await reads.LinesOfOtherReportsAsync(id, ids, ct)).Count != 0)
            throw new ConflictException("Идентификатор строки уже занят другим отчётом.");

        var old = report?.Lines.ToDictionary(l => l.Id) ?? [];
        var typeIds = namedLines.Where(l => l.WorkTypeId.HasValue && old.GetValueOrDefault(l.Id)?.WorkTypeId != l.WorkTypeId)
            .Select(l => l.WorkTypeId!.Value).Distinct().ToArray();
        var types = typeIds.Length == 0 ? [] : await workTypes.GetAsync(typeIds, ct)
            ?? throw new WorkDirectoryMissingException(IModuleWorkTypes.NotSetUp);
        var known = types.ToDictionary(t => t.Id);

        var assignmentIds = namedLines.Select(l => l.DailyAssignmentId).OfType<Guid>().Distinct().Order().ToArray();
        // Между проверкой подтверждения и записью отмена или перевыдача не должны сменить состояние задания.
        foreach (var assignment in assignmentIds) await assignments.LockAsync(assignment, ct);
        var issued = await assignments.ForReport(employee, body.Date, assignmentIds).ToDictionaryAsync(a => a.Id, ct);
        var used = new HashSet<Guid>();

        return namedLines.Select(input =>
        {
            if (input.SectionId is not null || input.WorkPlanItemId is not null || input.Hours is not null)
                throw new InvalidRequestException("Внепроектная строка не содержит раздела, позиции перечня или часов.");
            var previous = old.GetValueOrDefault(input.Id);
            var link = input.DailyAssignmentId;
            var row = link is { } issuedId ? issued.GetValueOrDefault(issuedId) ?? throw BadLink(delivery) : null;
            Guid? unit = null;
            if (input.WorkTypeId is { } type)
            {
                if (previous?.WorkTypeId == type) unit = previous.UnitId;
                else if (known.GetValueOrDefault(type) is { Archived: false, UnitId: { } activeUnit })
                    unit = row?.WorkTypeId == type ? row.UnitId : activeUnit;
                else throw new InvalidRequestException("Выберите действующий вид работы с единицей измерения.");
            }
            if (input.UnitId is { } provided && provided != unit)
                throw new InvalidRequestException("Используйте штатную единицу измерения вида работы.");
            var description = NonProjectWork.Check(input.WorkTypeId, unit, input.Description, input.Volume);

            if (row is not null)
            {
                var assignment = row.Id;
                var matches = row.WorkTypeId == input.WorkTypeId && row.UnitId == unit
                    && (row.WorkTypeId is not null || row.Name == description);
                if (!matches)
                {
                    if (previous?.DailyAssignmentId != assignment) throw BadLink(delivery);
                    link = null;
                }
                else
                {
                    if (!used.Add(assignment)) throw BadLink(delivery);
                    var alreadyLinked = previous?.DailyAssignmentId == assignment;
                    if (!alreadyLinked)
                    {
                        if (delivery is not null)
                            proofs.Verify(input.AssignmentProof, delivery.Access, row);
                        else if (row.Excluded)
                            throw new NonProjectAssignmentCancelledException();
                    }
                }
            }

            return new NonProjectLineValues(input.Id, input.WorkTypeId, unit, description, input.Volume, link, input.Comment);
        }).ToArray();
    }

    private static Exception BadLink(FieldReportDelivery? delivery) => delivery is null
        ? new InvalidRequestException("Строка не соответствует доступному заданию этой смены.")
        : NonProjectAssignmentProofs.Invalid();
}
