using BHS.CRG.Modules.Access;

namespace BHS.CRG.Modules.Exchange;

/// <summary>Графики как источник заданий. Потребитель проверяет назначение или охват стройки.</summary>
[ModuleContract("plan", "Графики для дневных заданий")]
public interface IDailyAssignmentSchedules
{
    const string OwnPermission = "plan.schedule.assignment";

    Task<ContractAnswer<IReadOnlyList<DailyAssignmentSchedule>>> ListAsync(
        ModuleReader reader, Guid constructionId, bool own, CancellationToken ct = default);

    Task<ContractAnswer<IReadOnlyList<DailyAssignmentScheduleWork>>> ReadAsync(
        ModuleReader reader, Guid constructionId, Guid scheduleId, bool own, CancellationToken ct = default);

    /// <summary>Work передаёт сотрудника из полевого допуска и стройку из его назначения. Ответ — только работы
    /// выбранного источника с назначением на сотрудника. Без выбора источник действует при единственном графике.</summary>
    Task<IReadOnlyList<DailyAssignmentScheduleWork>> ReadForFieldAsync(
        Guid constructionId, Guid? configuredScheduleId, Guid employeeId, CancellationToken ct);
}

public sealed record DailyAssignmentSchedule(Guid Id, string Name);

public sealed record DailyAssignmentScheduleWork(
    Guid Id, Guid PlanItemId, Guid WorkTypeId, Guid? SectionId, Guid UnitId, string Name,
    DateOnly? Start, DateOnly? End, decimal? Volume, IReadOnlyList<Guid> EmployeeIds);
