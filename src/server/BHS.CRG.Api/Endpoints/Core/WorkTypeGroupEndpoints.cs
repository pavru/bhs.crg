using System.Globalization;
using System.Numerics;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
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
        read.MapGet("/groups/memberships", ListMembershipsAsync);
        read.MapGet("/{id:guid}/groups", AssignmentsAsync);
        edit.MapPost("/groups", CreateAsync);
        edit.MapPut("/groups/{id:guid}", UpdateAsync);
        edit.MapPost("/groups/{id:guid}/archive", ArchiveAsync);
        edit.MapPut("/{id:guid}/groups", AssignAsync);
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken ct)
    {
        var groups = await ActiveGroups(db, ct);
        return Results.Ok(ClassificationGroupRows.InTreeOrder(groups).Select(group => View(group, groups)).ToArray());
    }

    private static async Task<IResult> ListMembershipsAsync(CatalogScope scope, Guid? scopeId,
        IRepository<DocumentType> types, AppDbContext db, CancellationToken ct)
    {
        var family = OwnDoorTypes.FindFamily(await types.GetAllAsync(ct), CoreRecordTypes.WorkTypeCode)?.Types;
        var typeIds = family?.Keys.ToArray() ?? [];
        var pairs = await (from membership in db.WorkTypeGroupMemberships
                           join card in db.DomainObjects on membership.WorkTypeId equals card.Id
                           where card.ScopeLevel == scope && card.ScopeId == scopeId && card.Facet == null
                               && typeIds.Contains(card.CompositeTypeId)
                           select new { membership.WorkTypeId, membership.GroupId }).ToListAsync(ct);
        return Results.Ok(pairs);
    }

    internal static async Task<HashSet<Guid>?> FilterAsync(AppDbContext db, Guid? groupId, CancellationToken ct)
    {
        var memberships = db.WorkTypeGroupMemberships.AsNoTracking();
        if (groupId is { } id)
        {
            var groups = await ActiveGroups(db, ct);
            if (!groups.ContainsKey(id)) return null;
            var children = groups.Values.ToLookup(ClassificationTrees.ParentId);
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
            if (ClassificationTrees.NormalizedGroupName(request.Name) is not { } name)
                return Results.BadRequest(new { error = ClassificationTrees.InvalidGroupName });
            var groups = await ActiveGroups(db, ct);
            if (MoveRefusal(groups, null, name, request.ParentId) is { } problem) return problem;
            var created = ClassificationGroupRows.Create(ClassificationTrees.WorkType, name, request.ParentId);
            db.DomainObjects.Add(created);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/work-types/groups/{created.Id}", View(created, groups));
        }, ct);

    private static Task<IResult> UpdateAsync(Guid id, GroupRequest request, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            var group = await db.InTree(ClassificationTrees.WorkType).SingleOrDefaultAsync(x => x.Id == id && x.ArchivedAt == null, ct);
            if (group is null) return GroupNotFound();
            if (!RecordSeen.Matches(group.Version, seen))
                return Results.Conflict(new { code = "stale-group", error = "Группу видов работ тем временем изменили. Перечитайте данные и повторите." });
            if (ClassificationTrees.NormalizedGroupName(request.Name) is not { } name)
                return Results.BadRequest(new { error = ClassificationTrees.InvalidGroupName });
            var groups = await ActiveGroups(db, ct);
            if (MoveRefusal(groups, id, name, request.ParentId) is { } problem) return problem;
            if (group.DisplayName != name || ClassificationTrees.ParentId(group) != request.ParentId)
                group.Update(name, ClassificationTrees.GroupData(ClassificationTrees.WorkType, request.ParentId));
            await db.SaveChangesAsync(ct);
            return Results.Ok(View(group, groups));
        }, ct);
    }

    private static Task<IResult> ArchiveAsync(
        Guid id, HttpRequest http, IDocumentTypeRepository types, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            var group = await db.InTree(ClassificationTrees.WorkType).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (group is null) return GroupNotFound();
            if (!RecordSeen.Matches(group.Version, seen))
                return Results.Conflict(new { code = "stale-group", error = "Группу видов работ тем временем изменили. Перечитайте данные и повторите." });
            var active = await ActiveGroups(db, ct);
            var children = active.Values.Where(child => ClassificationTrees.ParentId(child) == id)
                .Select(child => new { child.Id, Name = child.DisplayName }).OrderBy(child => child.Name).ToList();
            var assignments = await (from membership in db.WorkTypeGroupMemberships
                                     join workType in db.DomainObjects on membership.WorkTypeId equals workType.Id
                                     where membership.GroupId == id
                                     orderby workType.DisplayName
                                     select new
                                     {
                                         Membership = membership, workType.CompositeTypeId, workType.DisplayName,
                                         IsDocument = workType.Facet != null,
                                     })
                .ToListAsync(ct);
            var definitions = assignments.Count == 0 ? null : await types.ReadStableDefinitionsAsync(ct);
            var family = definitions is null ? null : OwnDoorTypes.FindFamily(definitions, CoreRecordTypes.WorkTypeCode)?.Types;
            var workTypes = assignments.Where(x => !x.IsDocument && family?.ContainsKey(x.CompositeTypeId) == true)
                .Select(x => new { Id = x.Membership.WorkTypeId, Name = x.DisplayName }).ToArray();
            if (children.Count > 0 || workTypes.Length > 0)
                return Results.Conflict(new
                {
                    error = "Перед архивированием перенесите дочерние группы и снимите назначения.",
                    children, workTypes,
                });

            // Оставшиеся назначения принадлежат записям, вышедшим из классификатора.
            // При архивировании удаляем только связи с этой группой и меняем версии затронутых наборов.
            if (assignments.Count > 0)
            {
                var cardIds = assignments.Select(x => x.Membership.WorkTypeId).ToArray();
                var sets = await db.WorkTypeGroupSets.Where(set => cardIds.Contains(set.WorkTypeId)).ToListAsync(ct);
                foreach (var set in sets) set.Advance();
                db.WorkTypeGroupMemberships.RemoveRange(assignments.Select(x => x.Membership));
                await db.SaveChangesAsync(ct);
            }
            var version = await ClassificationGroupRows.ArchiveAsync(db, group, ct);
            return Results.Ok(new { group.Id, Archived = true, Version = version });
        }, ct);
    }

    private static async Task<IResult> AssignmentsAsync(
        Guid id, IMediator mediator, IRepository<DocumentType> types, AppDbContext db, CancellationToken ct)
    {
        // Набор и его версия — одним чтением. Без записи у нового набора версия 0.
        var saved = await db.WorkTypeGroupSets.AsNoTracking()
            .Where(x => x.WorkTypeId == id && db.DomainObjects.Any(card => card.Id == id && card.Facet == null))
            .Select(x => new
            {
                x.Version,
                GroupIds = db.WorkTypeGroupMemberships.Where(m => m.WorkTypeId == x.WorkTypeId)
                    .OrderBy(m => m.GroupId).Select(m => m.GroupId).ToArray(),
            }).SingleOrDefaultAsync(ct);
        if (saved is null && await WorkTypeEndpoints.WorkTypeAsync(id, mediator, types, ct) is null)
            return Results.NotFound();
        return Results.Ok(new WorkTypeGroupAssignments(id, FormatVersion(saved?.Version), saved?.GroupIds ?? []));
    }

    private static Task<IResult> AssignAsync(
        Guid id, AssignmentRequest request, HttpRequest http, IDocumentTypeRepository types,
        IDomainObjectRepository objects, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            await using var locked = await objects.ReadForUpdateAsync([id], ct);
            if (locked.Objects.SingleOrDefault() is not { IsDocument: false } entry)
                return Results.NotFound();

            var definitions = await types.ReadStableDefinitionsAsync(ct);
            var current = OwnDoorTypes.FindFamily(definitions, CoreRecordTypes.WorkTypeCode)?.Types.ContainsKey(entry.CompositeTypeId) == true;
            var set = await db.WorkTypeGroupSets.SingleOrDefaultAsync(x => x.WorkTypeId == id, ct);
            if (!current && set is null) return Results.NotFound();
            if (current && entry.IsArchived)
                return Results.Conflict(new { error = "Архивный вид работы сохраняет свои назначения. Верните его из архива для правки." });
            if (VersionRefusal(seen, set?.Version, "Назначения вида работ") is { } version) return version;
            if (request.GroupIds is null)
                return Results.BadRequest(new { error = "Передайте список «groupIds». Пустой список снимает все назначения." });
            var wanted = request.GroupIds.ToHashSet();
            var before = await db.WorkTypeGroupMemberships.Where(x => x.WorkTypeId == id).ToListAsync(ct);
            var previous = before.Select(x => x.GroupId).ToHashSet();
            if (!current && !wanted.IsSubsetOf(previous))
                return Results.BadRequest(new { error = "У записи вне классификатора можно только снять прежние назначения." });
            if (current)
            {
                var allowedCount = await db.InTree(ClassificationTrees.WorkType).CountAsync(x => x.ArchivedAt == null && wanted.Contains(x.Id), ct);
                if (allowedCount != wanted.Count)
                    return Results.BadRequest(new { error = "Список содержит неизвестную или архивную группу. Перечитайте классификатор." });
            }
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

    private static Task<Dictionary<Guid, DomainObject>> ActiveGroups(AppDbContext db, CancellationToken ct) =>
        ClassificationGroupRows.ActiveAsync(db, ClassificationTrees.WorkType, ct);

    private static IResult? MoveRefusal(IReadOnlyDictionary<Guid, DomainObject> groups, Guid? id, string name, Guid? parentId) =>
        parentId is { } parent && !groups.ContainsKey(parent)
            ? Results.BadRequest(new { error = "Родитель не найден или находится в архиве." })
            : ClassificationGroupRows.CheckMove(groups, id, name, parentId) is { } problem
                ? Results.Conflict(new { error = problem })
                : null;

    private static WorkTypeGroupView View(DomainObject group, IReadOnlyDictionary<Guid, DomainObject> groups) =>
        new(group.Id, group.DisplayName ?? "", ClassificationTrees.ParentId(group), group.Version,
            ClassificationGroupRows.Path(group, groups));

    internal static IResult GroupNotFound() => Results.NotFound(new { error = "Группа видов работ не найдена." });

    private static IResult? VersionRefusal(string seen, Guid? version, string title) =>
        RecordSeen.Matches(FormatVersion(version), seen) ? null
            : Results.Conflict(new { error = $"{title} тем временем изменили. Перечитайте данные и повторите." });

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
