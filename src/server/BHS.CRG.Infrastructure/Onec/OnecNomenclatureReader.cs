using System.Text.Json;

namespace BHS.CRG.Infrastructure.Onec;

public sealed record OnecNomenclatureRow(
    OnecEntityKind Kind, Guid RefKey, Guid? ParentKey, Guid? UnitKey, Guid? CategoryKey,
    string? Code, string? Description, string? Article, string? DataVersion, bool IsFolder, bool DeletionMark);

public sealed class OnecNomenclatureReader(IHttpClientFactory factory)
{
    private const int PageSize = 50;
    private const int MaxCollectionRows = 200_000;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(10);
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };

    public async Task CheckAsync(OnecSourceConnection source, CancellationToken ct)
    {
        using var http = CreateClient(source);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(AttemptTimeout);
        try
        {
            await CheckMetadataAsync(new OnecODataClient(http, source), deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OnecODataException("source-timeout");
        }
    }

    public async Task CheckConnectionAsync(OnecSourceConnection source, CancellationToken ct)
    {
        using var http = CreateClient(source);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var client = new OnecODataClient(http, source);
        try
        {
            await CheckMetadataAsync(client, deadline.Token);
            foreach (var catalog in new[] { UnfODataProfile.Nomenclature, UnfODataProfile.Category, UnfODataProfile.Unit })
            {
                using var body = await client.GetPageAsync(catalog.Name, catalog.Projection, 1, 0, deadline.Token);
                using var document = await ParseJsonAsync(body, deadline.Token);
                var root = document.RootElement;
                RequireObject(root);
                if (!root.TryGetProperty("value", out var page) || page.ValueKind != JsonValueKind.Array
                    || page.GetArrayLength() > 1)
                    throw InvalidSelection();
                foreach (var row in page.EnumerateArray())
                    ParseRow(row, catalog.Kind);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OnecODataException("source-timeout");
        }
    }

    private HttpClient CreateClient(OnecSourceConnection source)
        => source.Managed ? OnecTransport.CreateClient(source) : factory.CreateClient(OnecSourceResolver.ClientName);

    public async Task<IReadOnlyList<OnecNomenclatureRow>> ReadAsync(OnecSourceConnection source, CancellationToken ct)
    {
        using var http = CreateClient(source);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(AttemptTimeout);
        try
        {
            return await ReadFullAsync(new OnecODataClient(http, source), deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OnecODataException("source-timeout");
        }
    }

    private static async Task CheckMetadataAsync(OnecODataClient client, CancellationToken ct)
    {
        using var metadata = await client.GetMetadataAsync(ct);
        await UnfODataProfile.ValidateAsync(metadata, ct);
    }

    private static async Task<IReadOnlyList<OnecNomenclatureRow>> ReadFullAsync(OnecODataClient client, CancellationToken ct)
    {
        await CheckMetadataAsync(client, ct);
        var nomenclature = await ReadTreeAsync(client, UnfODataProfile.Nomenclature, ct);
        var categories = await ReadTreeAsync(client, UnfODataProfile.Category, ct);
        if (nomenclature.Values.Any(row => row.CategoryKey is { } key && !categories.ContainsKey(key)))
            throw new OnecODataException("unresolved-category");

        List<OnecNomenclatureRow> rows = [.. nomenclature.Values, .. categories.Values];
        var unitKeys = rows.Select(row => row.UnitKey).OfType<Guid>().Distinct().ToArray();
        foreach (var key in unitKeys)
            rows.Add(await ReadUnitAsync(client, key, ct));
        return rows;
    }

    private static async Task<Dictionary<Guid, OnecNomenclatureRow>> ReadTreeAsync(
        OnecODataClient client, UnfODataProfile.Catalog catalog, CancellationToken ct)
    {
        var rows = new Dictionary<Guid, OnecNomenclatureRow>();
        var projection = catalog.Projection;
        while (true)
        {
            using var body = await client.GetPageAsync(catalog.Name, projection, PageSize, rows.Count, ct);
            using var document = await ParseJsonAsync(body, ct);
            var root = document.RootElement;
            RequireObject(root);
            if (!root.TryGetProperty("value", out var page) || page.ValueKind != JsonValueKind.Array)
                throw InvalidSelection();
            var size = page.GetArrayLength();
            if (size > PageSize || rows.Count + size > MaxCollectionRows)
                throw new OnecODataException("source-selection-limit");
            if (size == 0)
                break;

            foreach (var element in page.EnumerateArray())
            {
                var row = ParseRow(element, catalog.Kind);
                if (!rows.TryAdd(row.RefKey, row))
                    throw new OnecODataException("duplicate-source-key");
            }
        }

        ValidateTree(rows, ct);
        return rows;
    }

    private static async Task<OnecNomenclatureRow> ReadUnitAsync(OnecODataClient client, Guid key, CancellationToken ct)
    {
        try
        {
            var unit = UnfODataProfile.Unit;
            using var body = await client.GetByKeyAsync(unit.Name, unit.Projection, key, ct);
            using var document = await ParseJsonAsync(body, ct);
            var parsed = ParseRow(document.RootElement, unit.Kind);
            if (parsed.RefKey != key)
                throw new OnecODataException("unresolved-unit");
            return parsed;
        }
        catch (OnecODataException error) when (error.Code == "source-resource-missing")
        {
            throw new OnecODataException("unresolved-unit");
        }
    }

    private static void ValidateTree(IReadOnlyDictionary<Guid, OnecNomenclatureRow> rows, CancellationToken ct)
    {
        var complete = new HashSet<Guid>();
        var path = new HashSet<Guid>();
        foreach (var row in rows.Values)
        {
            ct.ThrowIfCancellationRequested();
            var current = row;
            while (!complete.Contains(current.RefKey))
            {
                if (!path.Add(current.RefKey))
                    throw new OnecODataException("invalid-source-tree");
                if (current.ParentKey is not { } key)
                    break;
                if (!rows.TryGetValue(key, out var parent) || !parent.IsFolder)
                    throw new OnecODataException("invalid-source-tree");
                current = parent;
            }

            complete.UnionWith(path);
            path.Clear();
        }
    }

    private static async Task<JsonDocument> ParseJsonAsync(Stream body, CancellationToken ct)
    {
        try
        {
            return await JsonDocument.ParseAsync(body, JsonOptions, ct);
        }
        catch (JsonException)
        {
            throw InvalidSelection();
        }
    }

    private static OnecNomenclatureRow ParseRow(JsonElement element, OnecEntityKind kind)
    {
        RequireObject(element);
        var refKey = OptionalKey(element, "Ref_Key") ?? throw InvalidSelection();
        var code = OptionalString(element, "Code");
        var description = OptionalString(element, "Description");
        var deletionMark = RequiredFlag(element, "DeletionMark");
        if (kind == OnecEntityKind.Unit)
            return new(kind, refKey, null, null, null, code, description, null, null, false, deletionMark);

        var parent = OptionalKey(element, "Parent_Key");
        var unit = OptionalKey(element, UnfODataProfile.UnitKey);
        var folder = RequiredFlag(element, "IsFolder");
        var dataVersion = OptionalString(element, "DataVersion");
        return kind == OnecEntityKind.Category
            ? new(kind, refKey, parent, unit, null, code, description, null, dataVersion, folder, deletionMark)
            : new(kind, refKey, parent, unit, OptionalKey(element, UnfODataProfile.CategoryKey), code, description,
                OptionalString(element, UnfODataProfile.Article), dataVersion, folder, deletionMark);
    }

    private static void RequireObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || element.TryGetProperty("odata.nextLink", out _)
            || element.TryGetProperty("@odata.nextLink", out _))
            throw InvalidSelection();
    }

    private static JsonElement Property(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? value : throw InvalidSelection();

    private static Guid? OptionalKey(JsonElement row, string name)
    {
        var value = Property(row, name);
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String || !value.TryGetGuid(out var key))
            throw InvalidSelection();
        return key == Guid.Empty ? null : key;
    }

    private static string? OptionalString(JsonElement row, string name)
    {
        var value = Property(row, name);
        return value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            _ => throw InvalidSelection()
        };
    }

    private static bool RequiredFlag(JsonElement row, string name) => Property(row, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw InvalidSelection()
    };

    private static OnecODataException InvalidSelection() => new("invalid-selection");
}
