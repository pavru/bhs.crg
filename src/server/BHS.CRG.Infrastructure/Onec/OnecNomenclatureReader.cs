using System.Text.Json;

namespace BHS.CRG.Infrastructure.Onec;

public sealed record OnecNomenclatureRow(
    OnecEntityKind Kind, Guid RefKey, Guid? ParentKey, Guid? UnitKey, Guid? CategoryKey,
    string? Code, string? Description, string? Article, string? DataVersion, bool IsFolder, bool DeletionMark,
    string? ItemType = null, string? FullDescription = null, string? InternationalAbbreviation = null,
    OnecSnapshotScope VisibleIn = OnecSnapshotScope.None);

public sealed partial class OnecNomenclatureReader(IHttpClientFactory factory)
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
        var checks = await CheckConnectionAsync(source, UnfODataProfile.Standard, ct);
        var failures = checks.Where(check => check.Error is not null)
            .ToDictionary(check => check.Direction, check => check.Error!);
        if (failures.Count != 0)
            throw new OnecODataException(failures.Values.First(), failures);
    }

    private HttpClient CreateClient(OnecSourceConnection source)
        => source.Managed ? OnecTransport.CreateClient(source) : factory.CreateClient(OnecSourceResolver.ClientName);

    private static async Task CheckMetadataAsync(OnecODataClient client, CancellationToken ct)
    {
        using var metadata = await client.GetMetadataAsync(ct);
        await UnfODataProfile.ValidateAsync(metadata, ct);
    }

    private static async Task<Dictionary<Guid, OnecNomenclatureRow>> ReadTreeAsync(
        OnecODataClient client, UnfODataProfile.Catalog catalog, OnecEntityKind kind, CancellationToken ct,
        string[]? optionalStrings = null, string? itemTypeField = null)
    {
        var rows = new Dictionary<Guid, OnecNomenclatureRow>();
        var projection = optionalStrings is { Length: > 0 }
            ? catalog.Projection + "," + string.Join(',', optionalStrings)
            : catalog.Projection;
        var hasParent = catalog.Fields.Any(field => field.Name == "Parent_Key");
        var hasFolder = catalog.Fields.Any(field => field.Name == "IsFolder");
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
                var row = ParseRow(element, kind, hasParent, hasFolder, optionalStrings, itemTypeField);
                if (!rows.TryAdd(row.RefKey, row))
                    throw new OnecODataException("duplicate-source-key");
            }
        }

        if (hasParent)
            ValidateTree(rows, hasFolder, ct);
        return rows;
    }

    private static void ValidateTree(IReadOnlyDictionary<Guid, OnecNomenclatureRow> rows, bool folders, CancellationToken ct)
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
                if (!rows.TryGetValue(key, out var parent) || folders && !parent.IsFolder)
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

    private static OnecNomenclatureRow ParseRow(JsonElement element, OnecEntityKind kind,
        bool hasParent = false, bool hasFolder = false, string[]? optionalStrings = null, string? itemTypeField = null)
    {
        RequireObject(element);
        var refKey = OptionalKey(element, "Ref_Key") ?? throw InvalidSelection();
        var code = OptionalString(element, "Code");
        var description = OptionalString(element, "Description");
        var deletionMark = RequiredFlag(element, "DeletionMark");
        if (kind == OnecEntityKind.Unit)
            return new(kind, refKey, null, null, null, code, description, null, null, false, deletionMark,
                FullDescription: ReadUnitField(element, optionalStrings, UnfODataProfile.UnitFullDescription),
                InternationalAbbreviation: ReadUnitField(element, optionalStrings, UnfODataProfile.UnitInternationalAbbreviation));

        var parent = hasParent ? OptionalKey(element, "Parent_Key") : null;
        var folder = hasFolder && RequiredFlag(element, "IsFolder");
        if (kind == OnecEntityKind.Project)
            return new(kind, refKey, parent, null, null, code, description, null, null, folder, deletionMark);
        var unit = OptionalKey(element, UnfODataProfile.UnitKey);
        var dataVersion = OptionalString(element, "DataVersion");
        return kind == OnecEntityKind.Category
            ? new(kind, refKey, parent, unit, null, code, description, null, dataVersion, folder, deletionMark)
            : new(kind, refKey, parent, unit, OptionalKey(element, UnfODataProfile.CategoryKey), code, description,
                OptionalString(element, UnfODataProfile.Article), dataVersion, folder, deletionMark,
                itemTypeField is null ? null : OptionalString(element, itemTypeField));
    }

    private static string? ReadUnitField(JsonElement row, string[]? available, string name) =>
        available?.Contains(name) == true && row.TryGetProperty(name, out _) ? OptionalString(row, name) : null;

    private static void RequireObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || element.TryGetProperty("odata.nextLink", out _)
            || element.TryGetProperty("@odata.nextLink", out _))
            throw InvalidSelection();
    }

    private static JsonElement ReadPage(JsonDocument document, int limit)
    {
        var root = document.RootElement;
        RequireObject(root);
        if (!root.TryGetProperty("value", out var page) || page.ValueKind != JsonValueKind.Array
            || page.GetArrayLength() > limit)
            throw InvalidSelection();
        return page;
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
