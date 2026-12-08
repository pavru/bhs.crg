using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Objects;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Запросы к экземплярам одного системного типа с обязательным ограничением по дереву.</summary>
public static class ClassificationGroupRows
{
    public static IQueryable<DomainObject> InTree(this AppDbContext db, string tree) =>
        db.DomainObjects.Where(group => group.CompositeTypeId == ClassificationTrees.GroupTypeId
            && group.ScopeLevel == CatalogScope.System && group.ScopeId == null && group.Facet == null
            && group.Data.RootElement.GetProperty(ClassificationTrees.TreeKey).GetString() == tree);

    public static Task<Dictionary<Guid, DomainObject>> ActiveAsync(AppDbContext db, string tree, CancellationToken ct) =>
        db.InTree(tree).AsNoTracking().Where(group => group.ArchivedAt == null).ToDictionaryAsync(group => group.Id, ct);

    public static DomainObject Create(string tree, string name, Guid? parentId) =>
        DomainObject.Create(ClassificationTrees.GroupTypeId, name, ClassificationTrees.GroupData(tree, parentId),
            CatalogScope.System, null);

    public static async Task<string> ArchiveAsync(AppDbContext db, DomainObject group, CancellationToken ct)
    {
        if (!group.IsArchived)
        {
            DateTimeOffset? archivedAt = DateTimeOffset.UtcNow;
            await db.DomainObjects.Where(row => row.Id == group.Id && row.CompositeTypeId == ClassificationTrees.GroupTypeId
                    && row.ArchivedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ArchivedAt, archivedAt), ct);
            var version = await db.DomainObjects.Where(row => row.Id == group.Id).Select(row => row.RowVersion).SingleAsync(ct);
            return version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return group.Version;
    }

    public static string[] Path(DomainObject group, IReadOnlyDictionary<Guid, DomainObject> groups)
    {
        var path = new Stack<string>();
        var visited = new HashSet<Guid>();
        var current = group;
        while (visited.Add(current.Id))
        {
            path.Push(current.DisplayName ?? "");
            if (ClassificationTrees.ParentId(current) is not { } parent || !groups.TryGetValue(parent, out current))
                break;
        }
        return [.. path];
    }

    public static IEnumerable<DomainObject> InTreeOrder(IReadOnlyDictionary<Guid, DomainObject> groups)
    {
        var children = groups.Values.OrderByDescending(row => row.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(row => row.Id).ToLookup(ClassificationTrees.ParentId);
        var pending = new Stack<DomainObject>(children[null]);
        while (pending.TryPop(out var row))
        {
            yield return row;
            foreach (var child in children[row.Id]) pending.Push(child);
        }
    }

    public static string? CheckMove(IReadOnlyDictionary<Guid, DomainObject> active, Guid? id, string name, Guid? parentId)
    {
        var visited = new HashSet<Guid>();
        for (var ancestor = parentId; ancestor is { } parent; ancestor = ClassificationTrees.ParentId(active[parent]))
        {
            if (parent == id || !visited.Add(parent)) return "Группу нельзя перенести в себя или своего потомка.";
            if (!active.ContainsKey(parent)) return "Родитель должен быть действующей группой этого дерева.";
        }

        return active.Values.Any(other => other.Id != id && ClassificationTrees.ParentId(other) == parentId
            && string.Equals(other.DisplayName, name, StringComparison.OrdinalIgnoreCase))
            ? "Группа с таким названием уже есть у этого родителя." : null;
    }
}
