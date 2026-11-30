using BHS.CRG.Application.Activity;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using Mediator;

namespace BHS.CRG.Application.Documents;

public sealed record PurgeWorkPlanItemsCommand(Guid Id, int PlanItems) : IRequest<PurgedWorkPlanItems>;

public sealed record PurgedWorkPlanItems(int PlanItems, int Constructions, int References);

public sealed record WorkPlanItemPurgeImpact(int PlanItems, int Constructions, DormantRelease Release);

public sealed class WorkPlanItemPurgeConflict(string message, WorkPlanItemPurgeImpact? impact)
    : ConflictException(message)
{
    public WorkPlanItemPurgeImpact? Impact { get; } = impact;
}

internal static class WorkPlanItemPurge
{
    public static Task<IReadOnlyList<WorkPlanItem>> FindAsync(
        IRepository<WorkPlanItem> items, Guid id, CancellationToken ct) =>
        items.FindAsync(item => item.WorkTypeId == id || item.UnitId == id, ct);

    public static async Task<WorkPlanItemPurgeImpact> InspectAsync(
        IReadOnlyList<WorkPlanItem> items, IRecordHolders holders, CancellationToken ct)
    {
        var holdings = await holders.FindAsync([.. items.Select(item => item.Id)], ct);
        var release = holdings.Release;
        // У позиций без держателей тоже есть выход: именно они держат запись справочника.
        if (holdings.IsUnverified || (holdings.Any && release is null))
            holdings.EnsureNone("позиции перечня работ");

        return new(items.Count, items.Select(item => item.ConstructionId).Distinct().Count(),
            release ?? new DormantRelease(0, []));
    }
}

public sealed class WorkPlanItemPurgeHandler(
    IRepository<DomainObject> records, IRepository<DocumentType> types,
    IRepository<WorkPlanItem> items, IRecordHolders holders, IActivityLog journal)
    : IRequestHandler<PurgeWorkPlanItemsCommand, PurgedWorkPlanItems>
{
    public async ValueTask<PurgedWorkPlanItems> Handle(PurgeWorkPlanItemsCommand cmd, CancellationToken ct)
    {
        var record = await records.GetByIdAsync(cmd.Id, ct) ?? throw new NotFoundException();
        var affected = await WorkPlanItemPurge.FindAsync(items, cmd.Id, ct);
        if (affected.Count == 0)
            throw new ConflictException("У записи больше нет позиций перечня работ. Повторите обычное удаление записи.");

        var impact = await WorkPlanItemPurge.InspectAsync(affected, holders, ct);
        if (cmd.PlanItems != impact.PlanItems)
            throw new WorkPlanItemPurgeConflict(
                $"Число позиций изменилось или было введено неверно. Сейчас их {impact.PlanItems}. " +
                "Ничего не удалено. Сверьте числа и подтвердите заново.", impact);

        foreach (var item in affected) items.Remove(item);
        await items.SaveChangesAsync(ct);

        var type = await types.GetByIdAsync(record.CompositeTypeId, ct);
        await journal.RecordAsync(
            ActivityActions.WorkPlanItemsPurged, record.Id.ToString(), RecordArchiveHandlers.Label(record, type),
            before: string.Join("; ", impact.Release.Holders.Select(h => $"{h.Owner}: {h.What} — {h.Rows} ({h.Address})")),
            after: $"удалено позиций: {impact.PlanItems}; строек: {impact.Constructions}; потеряно ссылок: {impact.Release.References}",
            ct: ct);

        return new(impact.PlanItems, impact.Constructions, impact.Release.References);
    }
}
