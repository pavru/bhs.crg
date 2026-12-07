using System.Data;
using System.Globalization;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Endpoints;
using BHS.CRG.Modules.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.PositionProgress;

internal sealed class PositionProgressDesk(PlanDbContext db, IModuleConstructions constructions, IModulePlanItems items,
    IModuleContracts contracts, IModuleReaders readers, IModuleUser user, TimeProvider time)
{
    private sealed record WorkSnapshot(string State, string? Permission, bool CanAllocate, EstimateActualWorksAnswer? Answer);

    internal async Task<PositionProgressPage> ReadAsync(Guid revisionId, string? cursor, int? limit, CancellationToken ct)
    {
        var after = 0;
        if (!string.IsNullOrEmpty(cursor) && !int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after))
            throw new InvalidRequestException("Передайте курсор из предыдущей страницы выполнения сметы.");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var location = await (from revision in db.EstimateRevisions.AsNoTracking()
                              join estimate in db.Estimates.AsNoTracking() on revision.EstimateId equals estimate.Id
                              where revision.Id == revisionId
                              select (Guid?)estimate.ConstructionId).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("Редакция сметы не найдена.");
        var site = await SiteAsync(location, ct);
        var sources = await PositionProgressSources.ReadAsync(db, items, site, ct);
        var pageSize = EstimateRowsEndpoints.PageSize(limit);
        var targets = sources.Targets.Where(t => t.Revision.Id == revisionId && t.Plan.IsPrimary && t.Plan.Order > after)
            .OrderBy(t => t.Plan.Order).GroupBy(t => t.Plan.RowId).Take(pageSize + 1).ToArray();
        var snapshot = await SnapshotAsync(site.Id, ct);
        IReadOnlyList<PositionFactProjection> facts = snapshot.Answer is null ? []
            : await ProjectAsync(site.Id, sources, snapshot.Answer.Items, ct);
        var shares = facts.SelectMany(f => f.Shares).ToLookup(s => s.Target.Plan.RowId);
        var reviews = facts.Where(f => f.IsManual).ToArray();
        var rows = targets.Take(pageSize).Select(group => Row(group, shares[group.Key], reviews, snapshot)).ToArray();
        var next = targets.Length > pageSize
            ? targets[pageSize - 1].First().Plan.Order.ToString(CultureInfo.InvariantCulture) : null;
        await tx.CommitAsync(ct);
        return new(site.Id, snapshot.State, snapshot.Permission, snapshot.CanAllocate, snapshot.Answer?.Diagnostics, rows, next);
    }

    internal async Task<PositionFactView> AllocationAsync(Guid constructionId, string key, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var fact = await FactAsync(constructionId, key, forWrite: false, ct);
        return View(fact);
    }

    internal async Task SaveAsync(Guid constructionId, string key, PositionFactWrite write,
        HttpRequest request, CancellationToken ct)
    {
        if (!SeenVersion.TryRead(request, out var seen)) throw new InvalidRequestException(SeenVersion.Malformed);
        if (seen is null) throw new InvalidRequestException("Передайте версию разноски в заголовке If-Match.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockScheduleSiteAsync(constructionId, ct);
        var fact = await FactAsync(constructionId, key, forWrite: true, ct);
        if (seen != fact.Version)
            throw new ConflictException("Факт или разноску тем временем изменили. Перечитайте факт.");
        if (write.Parts is null)
            throw new InvalidRequestException("Передайте полный набор частей разноски.");
        if (write.Parts.Count != 0 && (fact.UnitId is null || fact.UnitId != write.UnitId))
            throw new InvalidRequestException("Укажите рабочую единицу принятого факта.");
        var parts = fact.Replace(write.Parts);
        var allocation = await db.PositionFactAllocations.FindAsync([constructionId, key], ct);
        if (allocation is null)
        {
            allocation = PositionFactAllocation.Create(constructionId, key);
            db.PositionFactAllocations.Add(allocation);
        }
        allocation.Replace(fact.Fact, fact.Fingerprint(parts), parts, user.Id, time.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Разноску тем временем изменили. Перечитайте факт.");
        }
    }

    private async Task<PositionFactProjection> FactAsync(Guid siteId, string key, bool forWrite, CancellationToken ct)
    {
        if (key.Length != 64 || key.Any(c => !char.IsAsciiHexDigitUpper(c)))
            throw new NotFoundException("Принятый объём не найден.");
        var site = await SiteAsync(siteId, ct);
        var snapshot = await SnapshotAsync(siteId, ct);
        if (snapshot.Answer is null)
            throw new ForbiddenException(snapshot.State == "hidden"
                ? "Требуется право чтения принятого факта." : "Учёт работ не подключён.");

        var sources = await PositionProgressSources.ReadAsync(db, items, site, ct);
        var facts = await ProjectAsync(site.Id, sources, snapshot.Answer.Items, ct, key);
        var fact = facts.SingleOrDefault();
        if (fact is { IsManual: true } && (fact.Candidates.Length != 0 || fact.Previous.Length != 0))
            return fact;
        if (forWrite)
            throw new ConflictException("Объём больше недоступен для этой разноски. Перечитайте факт.");
        throw new NotFoundException("Объём для ручной разноски не найден в этой стройке.");
    }

    private async Task<WorkSnapshot> SnapshotAsync(Guid site, CancellationToken ct)
    {
        if (contracts.Get<IEstimateActualWorks>() is not ModuleContractAnswer<IEstimateActualWorks>.Connected connected)
            return new("not-connected", null, false, null);
        var reader = await readers.ForRequestAsync(ct);
        return await connected.Contract.ReadForEstimateAsync(reader, new(site), ct) switch
        {
            ContractAnswer<EstimateActualWorksAnswer>.Shown shown =>
                new(shown.Value.Diagnostics.IsPartial() ? "partial" : "ok", null,
                    reader.Allows("work") && reader.Allows(PlanModule.EstimateEdit), shown.Value),
            ContractAnswer<EstimateActualWorksAnswer>.Hidden hidden => new("hidden", hidden.Permission, false, null),
            _ => throw new ForbiddenException("Принятый факт недоступен в текущих правах."),
        };
    }

    private async Task<ModuleConstruction> SiteAsync(Guid id, CancellationToken ct) =>
        (await constructions.ListAsync(ct)).SingleOrDefault(s => s.Id == id)
            ?? throw new NotFoundException("Стройка не найдена.");

    private async Task<IReadOnlyList<PositionFactProjection>> ProjectAsync(Guid site, PositionProgressSources sources,
        IReadOnlyList<EstimateActualWork> facts, CancellationToken ct, string? key = null)
    {
        var savedQuery = db.PositionFactAllocations.AsNoTracking().Where(a => a.ConstructionId == site);
        if (key is not null) savedQuery = savedQuery.Where(a => a.Key == key);
        var saved = await savedQuery.ToDictionaryAsync(a => a.Key, ct);
        var result = new List<PositionFactProjection>();
        foreach (var fact in facts)
        {
            var factKey = PositionFactAllocation.KeyOf(fact);
            if (key is not null && key != factKey) continue;
            saved.Remove(factKey, out var allocation);
            result.Add(new(sources, factKey, fact, allocation, true));
        }
        foreach (var allocation in saved.Values)
        {
            if (allocation.Parts().Length == 0) continue;
            var previous = new EstimateActualWork(new(allocation.PlanItemId, allocation.Date, allocation.Shift,
                allocation.SectionId, 0), allocation.ScheduleWorkId, "missing", false);
            result.Add(new(sources, allocation.Key, previous, allocation, false));
        }
        return result;
    }

    private static PositionProgressRow Row(IGrouping<Guid, ProgressTarget> targets, IEnumerable<FactShare> shares,
        PositionFactProjection[] reviews, WorkSnapshot snapshot)
    {
        var plans = targets.Select(t => t.Plan.Volume).ToArray();
        decimal? plan = plans.All(p => p.HasValue) ? plans.Sum() : null;
        var credited = shares.ToArray();
        var facts = reviews.Where(f => f.Mentions(targets.Key)).Select(Summary).ToArray();
        var reviewNeeded = facts.Any(f => f.State != "distributed");
        var state = snapshot.Answer is null ? snapshot.State : reviewNeeded ? "review" : snapshot.State;
        decimal? actual = credited.Length != 0 ? credited.Sum(s => s.Volume) : state == "ok" ? 0m : null;
        var percent = plan is > 0m ? actual / plan * 100m : null;
        return new(targets.Key, targets.First().Plan.Item.UnitId, plan, actual, percent, state, facts);
    }

    private static PositionFactView View(PositionFactProjection fact) => new(Summary(fact), fact.Version,
        [.. fact.Candidates.OrderBy(t => t.Revision.EstimateName).ThenBy(t => t.Plan.Order)
            .Select(t => new PositionFactTarget(t.Revision.Id, t.Plan.RowId, t.AssignmentId, t.Revision.EstimateName,
                t.Revision.Number, t.Plan.Number ?? t.Plan.Order.ToString(CultureInfo.InvariantCulture),
                t.Plan.Name, t.Plan.Volume, fact.Editable(t)))], fact.Previous);

    private static PositionFactSummary Summary(PositionFactProjection fact) =>
        new(fact.Key, fact.Fact.Work.Date, fact.Fact.Work.Shift, fact.Fact.Work.SectionId, fact.SectionName, fact.UnitId,
            fact.Fact.Work.Volume, fact.Remaining, fact.IsStale ? "stale"
                : fact.Remaining == 0 ? "distributed" : fact.Fact.ScheduleWorkId.HasValue ? "missing-source" : "unallocated");
}
