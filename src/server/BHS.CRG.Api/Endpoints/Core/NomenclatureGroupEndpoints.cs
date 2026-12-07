using System.Data;
using System.Globalization;
using System.Numerics;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Core;

internal static class NomenclatureGroupEndpoints
{
    internal static void MapNomenclatureGroups(this IEndpointRouteBuilder app)
    {
        var catalog = app.MapGroup("/api/nomenclature")
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.CatalogRead));
        catalog.MapGet("/groups/context", ContextAsync);
        catalog.MapGet("/groups", ListAsync);
        catalog.MapGet("/groups/memberships", FilterAsync);
        catalog.MapGet("/{id:guid}/groups", AssignmentsAsync);
        var edit = catalog.MapGroup("").RequireAuthorization(AppPolicies.Permission(NomenclatureIntakeEndpoints.Permission));
        edit.MapPost("/groups", CreateAsync);
        edit.MapPut("/groups/{id:guid}", UpdateAsync);
        edit.MapPost("/groups/{id:guid}/archive", ArchiveAsync);
        edit.MapPut("/{id:guid}/groups", AssignAsync);
    }

    private static async Task<IResult> ContextAsync(AppDbContext db, CancellationToken ct)
    {
        var (role, types) = await DirectoryAsync(db, ct);
        return Results.Ok(new
        {
            status = role.Root is null ? "role-unavailable" : "ready",
            rootTypeId = role.Root?.Id,
            types = types.OrderBy(x => x.Value, StringComparer.CurrentCultureIgnoreCase)
                .Select(x => new { id = x.Key, name = x.Value }),
        });
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken ct)
    {
        var groups = await ActiveGroups(db, ct);
        var children = groups.Values.OrderByDescending(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(g => g.Id).ToLookup(g => g.ParentId);
        var stack = new Stack<NomenclatureGroup>(children[null]);
        var result = new List<GroupView>(groups.Count);
        while (stack.TryPop(out var group))
        {
            result.Add(View(group, groups));
            foreach (var child in children[group.Id]) stack.Push(child);
        }
        return Results.Ok(result);
    }

    private static async Task<IResult> FilterAsync(Guid? groupId, bool? ungrouped, string? purpose,
        AppDbContext db, CancellationToken ct)
    {
        if (CommonDataEndpoints.Purpose(purpose) is not { } records) return CommonDataEndpoints.PurposeRequired();
        if (groupId.HasValue == (ungrouped == true))
            return Results.BadRequest(new { error = "Укажите группу или отбор «Без группы»." });

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var (role, family) = await DirectoryAsync(db, ct);
        if (role.Root is null) return Problem("role-unavailable");
        var typeIds = family.Keys.ToArray();
        var cards = SystemCards(db, records).Where(card => typeIds.Contains(card.CompositeTypeId));
        if (groupId is { } id)
        {
            var groups = await ActiveGroups(db, ct);
            if (!groups.ContainsKey(id)) return GroupNotFound();
            var children = groups.Values.ToLookup(x => x.ParentId);
            var branch = new HashSet<Guid> { id };
            var queue = new Queue<Guid>();
            queue.Enqueue(id);
            while (queue.TryDequeue(out var parent))
                foreach (var child in children[parent])
                    if (branch.Add(child.Id)) queue.Enqueue(child.Id);
            cards = cards.Where(card => db.NomenclatureGroupMemberships.Any(m =>
                m.PositionId == card.Id && branch.Contains(m.GroupId)));
        }
        else
            cards = cards.Where(card => !db.NomenclatureGroupMemberships.Any(m => m.PositionId == card.Id));
        return Results.Ok(await cards.Select(card => card.Id).OrderBy(id => id).ToArrayAsync(ct));
    }

    private static async Task<IResult> AssignmentsAsync(Guid id, AppDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var card = await SystemCards(db, RecordsFor.Display).Where(x => x.Id == id)
            .Select(x => new { x.CompositeTypeId, x.ArchivedAt }).SingleOrDefaultAsync(ct);
        if (card is null) return Results.NotFound();
        var saved = await db.NomenclatureGroupSets.AsNoTracking().Where(x => x.PositionId == id)
            .Select(x => new
            {
                x.Version,
                GroupIds = db.NomenclatureGroupMemberships.Where(m => m.PositionId == id)
                    .OrderBy(m => m.GroupId).Select(m => m.GroupId).ToArray(),
            }).SingleOrDefaultAsync(ct);
        var directory = await DirectoryAsync(db, ct);
        return Results.Ok(new AssignmentView(id, Version(saved?.Version), saved?.GroupIds ?? [],
            Ineligibility(card.CompositeTypeId, card.ArchivedAt is not null, directory)));
    }

    private static Task<IResult> CreateAsync(GroupRequest request, AppDbContext db, CancellationToken ct) =>
        WriteAsync(db, async () =>
        {
            if (WorkTypeGroup.NormalizedNameOrNull(request.Name) is not { } name) return InvalidName();
            var groups = await ActiveGroups(db, ct);
            if (MoveRefusal(groups, null, name, request.ParentId) is { } refusal) return refusal;
            var group = NomenclatureGroup.Create(name, request.ParentId);
            db.NomenclatureGroups.Add(group);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/nomenclature/groups/{group.Id}", View(group, groups));
        }, ct);

    private static Task<IResult> UpdateAsync(Guid id, GroupRequest request, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            var group = await db.NomenclatureGroups.FindAsync([id], ct);
            if (group is null) return GroupNotFound();
            if (!RecordSeen.Matches(Version(group.Version), seen)) return Problem("stale-group");
            if (group.Archived) return GroupNotFound();
            if (WorkTypeGroup.NormalizedNameOrNull(request.Name) is not { } name) return InvalidName();
            var groups = await ActiveGroups(db, ct);
            if (MoveRefusal(groups, id, name, request.ParentId) is { } invalid) return invalid;
            group.RestoreState(name, request.ParentId, false);
            await db.SaveChangesAsync(ct);
            return Results.Ok(View(group, groups));
        }, ct);
    }

    private static Task<IResult> ArchiveAsync(Guid id, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            var group = await db.NomenclatureGroups.FindAsync([id], ct);
            if (group is null) return GroupNotFound();
            if (!RecordSeen.Matches(Version(group.Version), seen)) return Problem("stale-group");
            var children = await db.NomenclatureGroups.Where(x => x.ParentId == id && !x.Archived)
                .OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToArrayAsync(ct);
            var positions = await db.NomenclatureGroupMemberships.Where(m => m.GroupId == id)
                .Join(db.DomainObjects, m => m.PositionId, card => card.Id,
                    (m, card) => new { card.Id, Name = card.DisplayName, Archived = card.ArchivedAt != null })
                .OrderBy(card => card.Name).ToArrayAsync(ct);
            if (children.Length > 0 || positions.Length > 0)
                return Results.Conflict(new { code = "group-in-use",
                    error = "Перед архивированием перенесите подгруппы и снимите назначения.", children, positions });
            group.Archive();
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { group.Id, group.Archived, Version = Version(group.Version) });
        }, ct);
    }

    private static Task<IResult> AssignAsync(Guid id, AssignmentRequest request, HttpRequest http,
        IDomainObjectRepository objects, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(db, async () =>
        {
            await using var locked = await objects.ReadForUpdateAsync([id], ct);
            var card = locked.Objects.SingleOrDefault();
            if (card is null || card.ScopeLevel != CatalogScope.System || card.Facet is not null)
                return Results.NotFound();
            var set = await db.NomenclatureGroupSets.FindAsync([id], ct);
            if (!RecordSeen.Matches(Version(set?.Version), seen)) return Problem("stale-assignments");
            if (request.GroupIds is null)
                return Results.BadRequest(new { error = "Передайте groupIds. Пустой список снимает все назначения." });
            var before = await db.NomenclatureGroupMemberships.Where(m => m.PositionId == id).ToListAsync(ct);
            var wanted = request.GroupIds.ToHashSet();
            var added = wanted.Except(before.Select(m => m.GroupId)).ToArray();
            var removed = before.Where(m => !wanted.Contains(m.GroupId)).ToArray();
            var reason = Ineligibility(card.CompositeTypeId, card.IsArchived, await DirectoryAsync(db, ct));
            if (added.Length > 0 && reason is not null) return Problem(reason);
            if (added.Length > 0 && await db.NomenclatureGroups.CountAsync(g => !g.Archived && added.Contains(g.Id), ct) != added.Length)
                return Results.BadRequest(new { error = "Список содержит неизвестную или архивную группу." });
            if (added.Length > 0 || removed.Length > 0)
            {
                if (set is null)
                {
                    set = NomenclatureGroupSet.Create(id);
                    db.NomenclatureGroupSets.Add(set);
                }
                else set.Advance();
                db.NomenclatureGroupMemberships.RemoveRange(removed);
                db.NomenclatureGroupMemberships.AddRange(added.Select(group => NomenclatureGroupMembership.Create(id, group)));
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(new AssignmentView(id, Version(set?.Version), [.. wanted.Order()], reason));
        }, ct);
    }

    private static IQueryable<DomainObject> SystemCards(AppDbContext db, RecordsFor purpose)
    {
        var query = db.DomainObjects.AsNoTracking().Where(x => x.ScopeLevel == CatalogScope.System && x.Facet == null);
        return purpose.HidesArchive() ? query.Where(x => x.ArchivedAt == null) : query;
    }

    private static async Task<(ResolvedRole Role, Dictionary<Guid, string> Types)> DirectoryAsync(AppDbContext db, CancellationToken ct)
    {
        var types = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        var role = RoleResolution.Role(FunctionalTag.RoleNomenclature, types);
        return (role, role.Root is null ? [] : types.Where(t => RoleResolution.IsDirectory(t) && role.Family.ContainsKey(t.Id))
            .ToDictionary(t => t.Id, t => role.Family[t.Id]));
    }

    private static string? Ineligibility(Guid typeId, bool archived, (ResolvedRole Role, Dictionary<Guid, string> Types) directory) =>
        directory.Role.Root is null ? "role-unavailable" : !directory.Types.ContainsKey(typeId) ? "outside-family" :
        archived ? "archived" : null;

    private static Task<Dictionary<Guid, NomenclatureGroup>> ActiveGroups(AppDbContext db, CancellationToken ct) =>
        db.NomenclatureGroups.AsNoTracking().Where(x => !x.Archived).ToDictionaryAsync(x => x.Id, ct);

    private static IResult? MoveRefusal(Dictionary<Guid, NomenclatureGroup> groups, Guid? id, string name, Guid? parentId)
    {
        if (parentId is { } parent && !groups.ContainsKey(parent))
            return Results.BadRequest(new { error = "Родитель не найден или находится в архиве." });
        for (var ancestor = parentId; ancestor is { } key; ancestor = groups[key].ParentId)
            if (key == id) return Results.Conflict(new { error = "Группу нельзя перенести в себя или в её подгруппу." });
        if (groups.Values.Any(x => x.Id != id && x.ParentId == parentId && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return Results.Conflict(new { error = "У выбранного родителя уже есть активная группа с таким названием." });
        return null;
    }

    private static GroupView View(NomenclatureGroup group, Dictionary<Guid, NomenclatureGroup> groups)
    {
        var path = new Stack<string>();
        for (NomenclatureGroup? node = group; node is not null; node = node.ParentId is { } id ? groups[id] : null)
            path.Push(node.Name);
        return new(group.Id, group.Name, group.ParentId, Version(group.Version), [.. path]);
    }

    private static IResult GroupNotFound() => Results.NotFound(new { error = "Группа не найдена." });
    private static IResult InvalidName() => Results.BadRequest(new { error = WorkTypeGroup.InvalidName });
    private static IResult Problem(string code) => Results.Conflict(new
    {
        code,
        error = code switch
        {
            "stale-group" => "Группу тем временем изменили. Перечитайте дерево.",
            "stale-assignments" => "Назначения тем временем изменили. Перечитайте карточку.",
            "role-unavailable" => "Роль справочника номенклатуры не обеспечена.",
            "archived" => "Карточка в архиве. Сохранённые назначения можно снять.",
            _ => "Карточка вне семейства номенклатуры. Сохранённые назначения можно снять.",
        },
    });

    private static string Version(Guid? value) => value is { } id
        ? new BigInteger(id.ToByteArray(), isUnsigned: true).ToString(CultureInfo.InvariantCulture)
        : "0";

    private static Task<IResult> WriteAsync(AppDbContext db, Func<Task<IResult>> write, CancellationToken ct) =>
        new DoorLock(db, AdvisoryLockKeys.NomenclatureGroups).RunAsync(async () => (await write(), true), ct);

    private sealed record GroupRequest(string? Name, Guid? ParentId);
    private sealed record AssignmentRequest(Guid[]? GroupIds);
    private sealed record GroupView(Guid Id, string Name, Guid? ParentId, string Version, string[] Path);
    private sealed record AssignmentView(Guid PositionId, string Version, Guid[] GroupIds, string? Ineligibility);
}
