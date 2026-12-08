using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Core;

internal static class CustomClassificationTreeEndpoints
{
    internal static void MapCustomClassificationTrees(this IEndpointRouteBuilder app)
    {
        var read = app.MapGroup("/api/classification-trees")
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.CatalogRead));
        read.MapGet("/", ListAsync);
        read.MapGet("/groups", GroupsAsync);
        var edit = read.MapGroup("").RequireAuthorization(AppPolicies.Permission(CorePermissions.CatalogEdit));
        edit.MapPost("/groups", CreateAsync);
        edit.MapPut("/groups/{id:guid}", UpdateAsync);
        edit.MapPost("/groups/{id:guid}/archive", ArchiveAsync);
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken ct) =>
        Results.Ok(await GetCustomOptionsAsync(db, ct));

    private static async Task<IResult> GroupsAsync(string tree, AppDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        if (!await IsCustomAsync(tree, db, ct)) return UnknownTree();
        var rows = await ClassificationGroupRows.ActiveAsync(db, tree, ct);
        return Results.Ok(ClassificationGroupRows.InTreeOrder(rows).Select(group => View(group, rows)).ToArray());
    }

    private static Task<IResult> CreateAsync(string tree, GroupRequest request, AppDbContext db, CancellationToken ct) =>
        WriteAsync(tree, db, async () =>
        {
            if (ClassificationTrees.NormalizedGroupName(request.Name) is not { } name) return InvalidName();
            var active = await ClassificationGroupRows.ActiveAsync(db, tree, ct);
            if (ClassificationGroupRows.CheckMove(active, null, name, request.ParentId) is { } problem)
                return Results.Conflict(new { error = problem });

            var created = ClassificationGroupRows.Create(tree, name, request.ParentId);
            db.DomainObjects.Add(created);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/classification-trees/groups?tree={Uri.EscapeDataString(tree)}", View(created, active));
        }, ct);

    private static Task<IResult> UpdateAsync(string tree, Guid id, GroupRequest request, HttpRequest http,
        AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(tree, db, async () =>
        {
            var group = await db.InTree(tree).SingleOrDefaultAsync(row => row.Id == id && row.ArchivedAt == null, ct);
            if (group is null) return UnknownGroup();
            if (!RecordSeen.Matches(group.Version, seen)) return Stale();
            if (ClassificationTrees.NormalizedGroupName(request.Name) is not { } name) return InvalidName();
            var active = await ClassificationGroupRows.ActiveAsync(db, tree, ct);
            if (ClassificationGroupRows.CheckMove(active, id, name, request.ParentId) is { } problem)
                return Results.Conflict(new { error = problem });

            if (group.DisplayName != name || ClassificationTrees.ParentId(group) != request.ParentId)
                group.Update(name, ClassificationTrees.GroupData(tree, request.ParentId));
            await db.SaveChangesAsync(ct);
            return Results.Ok(View(group, active));
        }, ct);
    }

    private static Task<IResult> ArchiveAsync(string tree, Guid id, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return WriteAsync(tree, db, async () =>
        {
            var group = await db.InTree(tree).SingleOrDefaultAsync(row => row.Id == id, ct);
            if (group is null) return UnknownGroup();
            if (!RecordSeen.Matches(group.Version, seen)) return Stale();
            var active = await ClassificationGroupRows.ActiveAsync(db, tree, ct);
            var children = active.Values.Where(child => ClassificationTrees.ParentId(child) == id)
                .Select(child => new { child.Id, Name = child.DisplayName }).ToArray();
            if (children.Length > 0)
                return Results.Conflict(new { code = "group-in-use", error = "Перед архивированием перенесите подгруппы.", children });

            return Results.Ok(new { group.Id, Archived = true, Version = await ClassificationGroupRows.ArchiveAsync(db, group, ct) });
        }, ct);
    }

    private static Task<IResult> WriteAsync(string tree, AppDbContext db, Func<Task<IResult>> change, CancellationToken ct) =>
        new DoorLock(db, AdvisoryLockKeys.CustomClassificationTrees).RunAsync(async () =>
        {
            IResult result = await IsCustomAsync(tree, db, ct) ? await change() : UnknownTree();
            return (result, result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 });
        }, ct);

    private static async Task<bool> IsCustomAsync(string tree, AppDbContext db, CancellationToken ct) =>
        !ClassificationTrees.IsSystem(tree) && (await GetCustomOptionsAsync(db, ct)).Any(value => value.Code == tree);

    private static async Task<ClassificationTrees.Option[]> GetCustomOptionsAsync(AppDbContext db, CancellationToken ct)
    {
        var definition = await db.EnumTypes.AsNoTracking().SingleAsync(item => item.Id == ClassificationTrees.EnumId, ct);
        return ClassificationTreeEnum.ReadValidatedOptions(definition).Where(value => !ClassificationTrees.IsSystem(value.Code)).ToArray();
    }

    private static IResult InvalidName() => Results.BadRequest(new { error = ClassificationTrees.InvalidGroupName });
    private static IResult UnknownTree() => Results.NotFound(new { error = "Пользовательское дерево не найдено." });
    private static IResult UnknownGroup() => Results.NotFound(new { error = "Группа не найдена в этом дереве." });
    private static IResult Stale() => Results.Conflict(new { code = "stale-group", error = RecordSeen.Moved });
    private static GroupView View(DomainObject group, IReadOnlyDictionary<Guid, DomainObject> active) =>
        new(group.Id, group.DisplayName ?? "", ClassificationTrees.ParentId(group), group.Version,
            ClassificationGroupRows.Path(group, active));

    private sealed record GroupView(Guid Id, string Name, Guid? ParentId, string Version, string[] Path);
    private sealed record GroupRequest(string? Name, Guid? ParentId);
}
