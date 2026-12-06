using System.Globalization;
using System.Numerics;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Core;

/// <summary>Локальные группы принадлежат классификатору. Назначение группы не меняет карточку вида работ.</summary>
internal static class WorkTypeGroupEndpoints
{
    internal static void Map(RouteGroupBuilder read, RouteGroupBuilder edit)
    {
        read.MapGet("/groups", ListAsync);
        read.MapGet("/{id:guid}/groups", AssignmentsAsync);
        edit.MapPost("/groups", CreateAsync);
        edit.MapPut("/groups/{id:guid}", UpdateAsync);
        edit.MapPost("/groups/{id:guid}/archive", ArchiveAsync);
        edit.MapPut("/{id:guid}/groups", AssignAsync);
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken ct)
    {
        var groups = await ActiveGroups(db, ct);
        var children = groups.Values.OrderByDescending(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(g => g.Id).ToLookup(g => g.ParentId);
        var stack = new Stack<WorkTypeGroup>(children[null]);
        var ordered = new List<WorkTypeGroupView>(groups.Count);
        while (stack.TryPop(out var group))
        {
            ordered.Add(View(group, groups));
            foreach (var child in children[group.Id]) stack.Push(child);
        }
        return Results.Ok(ordered);
    }

    internal static async Task<HashSet<Guid>> FilterAsync(AppDbContext db, Guid? groupId, bool ungrouped, CancellationToken ct)
    {
        if (groupId is not null && ungrouped)
            throw new InvalidRequestException("Выберите либо ветку классификатора, либо виды без группы.");
        var memberships = db.WorkTypeGroupMemberships.AsNoTracking();
        if (groupId is { } id)
        {
            var groups = await ActiveGroups(db, ct);
            if (!groups.ContainsKey(id)) throw new NotFoundException("Группа видов работ не найдена.");
            var children = groups.Values.ToLookup(x => x.ParentId);
            var branch = new HashSet<Guid> { id };
            var queue = new Queue<Guid>();
            queue.Enqueue(id);
            while (queue.TryDequeue(out var parent))
                foreach (var child in children[parent])
                    if (branch.Add(child.Id)) queue.Enqueue(child.Id);

            memberships = memberships.Where(x => branch.Contains(x.GroupId));
        }
        return await memberships.Select(x => x.WorkTypeId).Distinct().ToHashSetAsync(ct);
    }

    private static Task<IResult> CreateAsync(GroupRequest request, AppDbContext db, CancellationToken ct) =>
        WriteAsync(db, async () =>
        {
            var name = WorkTypeGroup.NormalizeName(request.Name);
            var groups = await ActiveGroups(db, ct);
            ValidateMove(groups, null, name, request.ParentId);
            var created = WorkTypeGroup.Create(name, request.ParentId);
            db.WorkTypeGroups.Add(created);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/work-types/groups/{created.Id}", View(created, groups));
        }, ct);

    private static Task<IResult> UpdateAsync(Guid id, GroupRequest request, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            var group = await db.WorkTypeGroups.SingleOrDefaultAsync(x => x.Id == id && !x.Archived, ct)
                ?? throw new NotFoundException("Группа видов работ не найдена.");
            EnsureVersion(seen, group.Version, "Группу видов работ");
            var name = WorkTypeGroup.NormalizeName(request.Name);
            var groups = await ActiveGroups(db, ct);
            ValidateMove(groups, id, name, request.ParentId);
            group.RenameAndMove(name, request.ParentId);
            await db.SaveChangesAsync(ct);
            return Results.Ok(View(group, groups));
        }, ct);
    }

    private static Task<IResult> ArchiveAsync(Guid id, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            var group = await db.WorkTypeGroups.SingleOrDefaultAsync(x => x.Id == id, ct)
                ?? throw new NotFoundException("Группа видов работ не найдена.");
            EnsureVersion(seen, group.Version, "Группу видов работ");
            var children = await db.WorkTypeGroups.AsNoTracking().Where(x => x.ParentId == id && !x.Archived)
                .Select(x => new { x.Id, x.Name }).OrderBy(x => x.Name).ToListAsync(ct);
            var workTypes = await (from membership in db.WorkTypeGroupMemberships
                                  join workType in db.DomainObjects on membership.WorkTypeId equals workType.Id
                                  where membership.GroupId == id
                                  orderby workType.DisplayName
                                  select new { workType.Id, Name = workType.DisplayName }).ToListAsync(ct);
            if (children.Count > 0 || workTypes.Count > 0)
                return Results.Conflict(new
                {
                    error = "Перед архивированием перенесите дочерние группы и снимите назначения.",
                    children, workTypes,
                });

            group.Archive();
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { group.Id, group.Archived, Version = FormatVersion(group.Version) });
        }, ct);
    }

    private static async Task<IResult> AssignmentsAsync(
        Guid id, IMediator mediator, IRepository<DocumentType> types, AppDbContext db, CancellationToken ct)
    {
        if (await WorkTypeEndpoints.WorkTypeAsync(id, mediator, types, ct) is null)
            return Results.NotFound();
        // Набор и его версия — одним чтением. Без записи у нового набора версия 0.
        var saved = await db.WorkTypeGroupSets.AsNoTracking().Where(x => x.WorkTypeId == id)
            .Select(x => new
            {
                x.Version,
                GroupIds = db.WorkTypeGroupMemberships.Where(m => m.WorkTypeId == x.WorkTypeId)
                    .OrderBy(m => m.GroupId).Select(m => m.GroupId).ToArray(),
            }).SingleOrDefaultAsync(ct);
        return Results.Ok(new WorkTypeGroupAssignments(id, FormatVersion(saved?.Version), saved?.GroupIds ?? []));
    }

    private static Task<IResult> AssignAsync(
        Guid id, AssignmentRequest request, HttpRequest http, IMediator mediator,
        IRepository<DocumentType> types, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            if (await WorkTypeEndpoints.WorkTypeAsync(id, mediator, types, ct) is not { } entry)
                return Results.NotFound();
            if (entry.IsArchived) throw new ConflictException("Архивный вид работы сохраняет свои назначения. Верните его из архива для правки.");
            var set = await db.WorkTypeGroupSets.SingleOrDefaultAsync(x => x.WorkTypeId == id, ct);
            EnsureVersion(seen, set?.Version, "Назначения вида работ");
            if (request.GroupIds is null) throw new InvalidRequestException("Передайте список «groupIds». Пустой список снимает все назначения.");
            var wanted = request.GroupIds.ToHashSet();
            var allowedCount = await db.WorkTypeGroups.CountAsync(x => !x.Archived && wanted.Contains(x.Id), ct);
            if (allowedCount != wanted.Count)
                throw new InvalidRequestException("Список содержит неизвестную или архивную группу. Перечитайте классификатор.");

            var before = await db.WorkTypeGroupMemberships.Where(x => x.WorkTypeId == id).ToListAsync(ct);
            var previous = before.Select(x => x.GroupId).ToHashSet();
            if (!previous.SetEquals(wanted))
            {
                if (set is null)
                {
                    set = WorkTypeGroupSet.Create(id);
                    db.WorkTypeGroupSets.Add(set);
                }
                db.WorkTypeGroupMemberships.RemoveRange(before.Where(x => !wanted.Contains(x.GroupId)));
                db.WorkTypeGroupMemberships.AddRange(wanted.Except(previous).Select(groupId => WorkTypeGroupMembership.Create(id, groupId)));
                set.Advance();
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(new WorkTypeGroupAssignments(id, FormatVersion(set?.Version), [.. wanted.Order()]));
        }, ct);
    }

    private static Task<Dictionary<Guid, WorkTypeGroup>> ActiveGroups(AppDbContext db, CancellationToken ct) =>
        db.WorkTypeGroups.AsNoTracking().Where(x => !x.Archived).ToDictionaryAsync(x => x.Id, ct);

    private static void ValidateMove(IReadOnlyDictionary<Guid, WorkTypeGroup> groups, Guid? id, string name, Guid? parentId)
    {
        if (parentId is { } parent && !groups.ContainsKey(parent))
            throw new InvalidRequestException("Родитель не найден или находится в архиве.");
        for (var ancestor = parentId; ancestor is { } key; ancestor = groups[key].ParentId)
            if (key == id) throw new ConflictException("Группу нельзя перенести в себя или в её подгруппу.");
        if (groups.Values.Any(x => x.Id != id && x.ParentId == parentId && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ConflictException("У выбранного родителя уже есть активная группа с таким названием.");
    }

    private static WorkTypeGroupView View(WorkTypeGroup group, IReadOnlyDictionary<Guid, WorkTypeGroup> groups)
    {
        var path = new Stack<string>();
        for (WorkTypeGroup? item = group; item is not null; item = item.ParentId is { } id ? groups[id] : null)
            path.Push(item.Name);
        return new(group.Id, group.Name, group.ParentId, FormatVersion(group.Version), [.. path]);
    }

    private static void EnsureVersion(string seen, Guid? version, string title)
    {
        if (!RecordSeen.Matches(FormatVersion(version), seen))
            throw new ConflictException($"{title} тем временем изменили. Перечитайте данные и повторите.");
    }

    // Общий If-Match принимает числовой токен. Кодируем UUID целиком, чтобы после восстановления
    // записи из копии токен отличался от старого и в том же экземпляре, и при переносе базы.
    private static string FormatVersion(Guid? version) => version is { } id
        ? new BigInteger(id.ToByteArray(), isUnsigned: true).ToString(CultureInfo.InvariantCulture)
        : "0";

    private static Task<IResult> WriteAsync(AppDbContext db, Func<Task<IResult>> write, CancellationToken ct) =>
        new DoorLock(db, AdvisoryLockKeys.WorkTypeGroups).RunAsync(async () => (await write(), true), ct);

    private sealed record GroupRequest(string? Name, Guid? ParentId);
    private sealed record AssignmentRequest(Guid[]? GroupIds);
    private sealed record WorkTypeGroupView(Guid Id, string Name, Guid? ParentId, string Version, string[] Path);
    private sealed record WorkTypeGroupAssignments(Guid WorkTypeId, string Version, Guid[] GroupIds);
}
