namespace BHS.CRG.Infrastructure.Onec;

public sealed partial class OnecNomenclatureReader
{
    internal sealed record SnapshotRead(OnecSnapshotKind Kind, IReadOnlyList<OnecNomenclatureRow> Rows,
        string? Error);

    internal async Task<SnapshotRead[]> ReadSnapshotsAsync(
        OnecSourceConnection source, OnecSnapshotScope scope, CancellationToken ct)
    {
        using var http = CreateClient(source);
        var client = new OnecODataClient(http, source);
        var publication = UnfODataProfile.Standard;
        using var metadataDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        metadataDeadline.CancelAfter(ConnectionCheckTimeout);
        (UnfODataProfile.Direction Direction, UnfODataProfile.Selection? Selection)[] selections;
        try
        {
            using var metadata = await client.GetMetadataAsync(metadataDeadline.Token);
            selections = await UnfODataProfile.InspectAsync(metadata, publication, metadataDeadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OnecODataException("source-timeout");
        }

        List<SnapshotRead> results = [];
        var includesNomenclature = (scope & (OnecSnapshotScope.Stock | OnecSnapshotScope.WorkTypes)) != 0;
        SnapshotRead? units = null;
        if (includesNomenclature || scope.HasFlag(OnecSnapshotScope.Units))
            units = await ReadDirectionAsync(OnecSnapshotKind.Units, async token =>
            {
                var selection = Require("units");
                await CheckDirectionAsync(client, selection, token);
                var rows = await ReadTreeAsync(client, selection.Direction.Catalog, OnecEntityKind.Unit, token,
                    selection.OptionalStrings);
                return rows.Values.ToArray();
            }, ct);
        if (units is not null && scope.HasFlag(OnecSnapshotScope.Units))
            results.Add(units);
        if (includesNomenclature)
            results.Add(await ReadDirectionAsync(OnecSnapshotKind.Nomenclature, async token =>
            {
                var stock = Require("stock");
                var work = Require("work-types");
                // Оба отбора используют один полный проход, включая строки неподдерживаемых типов.
                await CheckDirectionAsync(client, stock, token);
                await CheckDirectionAsync(client, work, token);
                await CheckDirectionAsync(client, new(new("categories", UnfODataProfile.Category, []), []), token);
                var items = await ReadTreeAsync(client, stock.Direction.Catalog, OnecEntityKind.Nomenclature,
                    token, itemTypeField: publication.ItemType);
                var categories = await ReadTreeAsync(client, UnfODataProfile.Category, OnecEntityKind.Category, token);
                if (items.Values.Any(row => row.CategoryKey is { } key && !categories.ContainsKey(key)))
                    throw new OnecODataException("unresolved-category");
                var classified = Classify(items, categories, publication);
                var unitKeys = items.Values.Concat(categories.Values).Select(row => row.UnitKey).OfType<Guid>().ToHashSet();
                if (unitKeys.Count == 0)
                    return classified;
                if (units is not { Error: null })
                    throw new OnecODataException(units?.Error ?? "unresolved-unit");
                if (!unitKeys.IsSubsetOf(units.Rows.Select(row => row.RefKey)))
                    throw new OnecODataException("unresolved-unit");
                var unitScopes = new Dictionary<Guid, OnecSnapshotScope>();
                foreach (var row in classified.Where(row => row.Kind == OnecEntityKind.Nomenclature))
                    if (row.UnitKey is { } key && row.VisibleIn != OnecSnapshotScope.None)
                        unitScopes[key] = unitScopes.GetValueOrDefault(key) | row.VisibleIn;
                return [.. classified, .. units.Rows.Where(row => unitScopes.ContainsKey(row.RefKey))
                    .Select(row => row with { VisibleIn = unitScopes[row.RefKey] })];
            }, ct));
        if (scope.HasFlag(OnecSnapshotScope.Projects))
            results.Add(await ReadDirectionAsync(OnecSnapshotKind.Projects, async token =>
            {
                var selection = Require("projects");
                await CheckDirectionAsync(client, selection, token);
                var projects = await ReadTreeAsync(client, selection.Direction.Catalog, OnecEntityKind.Project, token);
                return projects.Values.ToArray();
            }, ct));
        return [.. results];

        UnfODataProfile.Selection Require(string name) =>
            selections.Single(candidate => candidate.Direction.Name == name).Selection ??
            throw new OnecODataException("incompatible-metadata");
    }

    private static IReadOnlyList<OnecNomenclatureRow> Classify(
        Dictionary<Guid, OnecNomenclatureRow> items, Dictionary<Guid, OnecNomenclatureRow> categories,
        UnfODataProfile.Publication publication)
    {
        Dictionary<Guid, OnecSnapshotScope> itemScopes = [];
        Dictionary<Guid, OnecSnapshotScope> categoryScopes = [];
        foreach (var item in items.Values.Where(item => !item.IsFolder))
        {
            var scope = item.ItemType == publication.StockValue ? OnecSnapshotScope.Stock
                : item.ItemType == publication.WorkValue ? OnecSnapshotScope.WorkTypes : OnecSnapshotScope.None;
            if (scope == OnecSnapshotScope.None) continue;
            MarkAncestors(items, itemScopes, item.RefKey, scope);
            MarkAncestors(categories, categoryScopes, item.CategoryKey, scope);
        }
        return [
            .. items.Values.Select(row => row with { VisibleIn = itemScopes.GetValueOrDefault(row.RefKey) }),
            .. categories.Values.Select(row => row with { VisibleIn = categoryScopes.GetValueOrDefault(row.RefKey) })
        ];
    }

    private static void MarkAncestors(Dictionary<Guid, OnecNomenclatureRow> tree,
        Dictionary<Guid, OnecSnapshotScope> scopes, Guid? start, OnecSnapshotScope scope)
    {
        for (var key = start; key is { } id && (scopes.GetValueOrDefault(id) & scope) == 0; key = tree[id].ParentKey)
            scopes[id] = scopes.GetValueOrDefault(id) | scope;
    }

    private static async Task<SnapshotRead> ReadDirectionAsync(OnecSnapshotKind kind,
        Func<CancellationToken, Task<IReadOnlyList<OnecNomenclatureRow>>> read, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(AttemptTimeout);
        try
        {
            return new(kind, await read(deadline.Token), null);
        }
        catch (OnecODataException ex)
        {
            return new(kind, [], ex.Code);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(kind, [], "source-timeout");
        }
    }
}
