using System.Text.Json;

namespace BHS.CRG.Infrastructure.Onec;

public sealed partial class OnecNomenclatureReader
{
    private static readonly TimeSpan ConnectionCheckTimeout = TimeSpan.FromSeconds(60);

    internal enum OptionalFieldState { Unavailable, Unsampled, Missing, Null, Empty, Present }

    internal sealed record DirectionCheck(string Direction, string? Error, bool SampleRead,
        IReadOnlyDictionary<string, OptionalFieldState> OptionalFields);

    internal async Task<IReadOnlyList<DirectionCheck>> CheckConnectionAsync(
        OnecSourceConnection source, UnfODataProfile.Publication publication, CancellationToken ct)
    {
        using var http = CreateClient(source);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ConnectionCheckTimeout);
        var client = new OnecODataClient(http, source);
        try
        {
            using var metadata = await client.GetMetadataAsync(deadline.Token);
            var directions = await UnfODataProfile.InspectAsync(metadata, publication, deadline.Token);
            List<DirectionCheck> checks = [];
            foreach (var (direction, selection) in directions)
            {
                if (selection is null)
                {
                    checks.Add(new(direction.Name, "incompatible-metadata", false, NoOptionalFields));
                    continue;
                }

                try
                {
                    checks.Add(await CheckDirectionAsync(client, selection, deadline.Token));
                }
                catch (OnecODataException ex)
                {
                    checks.Add(new(direction.Name, ex.Code, false, NoOptionalFields));
                }
            }
            if (checks.Any(check => check.Error is null && check.Direction is "stock" or "work-types"))
            {
                var categories = new UnfODataProfile.Direction("categories", UnfODataProfile.Category, []);
                try
                {
                    await CheckDirectionAsync(client, new(categories, []), deadline.Token);
                }
                catch (OnecODataException ex)
                {
                    for (var index = 0; index < checks.Count; index++)
                    {
                        var check = checks[index];
                        if (check.Error is null && check.Direction is "stock" or "work-types")
                            checks[index] = check with { Error = ex.Code };
                    }
                }
            }
            return checks;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OnecODataException("source-timeout");
        }
    }

    private static readonly IReadOnlyDictionary<string, OptionalFieldState> NoOptionalFields =
        new Dictionary<string, OptionalFieldState>();

    private static async Task<DirectionCheck> CheckDirectionAsync(
        OnecODataClient client, UnfODataProfile.Selection selection, CancellationToken ct)
    {
        var direction = selection.Direction;
        var catalog = direction.Catalog;
        var filter = direction.TypeField is null
            ? null
            : $"IsFolder eq false and {direction.TypeField} eq '{direction.TypeValue!.Replace("'", "''", StringComparison.Ordinal)}'";
        using var body = await client.GetPageAsync(catalog.Name, selection.Projection, 1, 0, ct, filter);
        using var document = await ParseJsonAsync(body, ct);
        var page = ReadPage(document, 1);
        var optional = direction.OptionalStrings.ToDictionary(name => name, name =>
            selection.OptionalStrings.Contains(name) ? OptionalFieldState.Unsampled : OptionalFieldState.Unavailable);
        if (page.GetArrayLength() == 0)
            return new(direction.Name, null, false, optional);

        var key = CheckSample(page[0], direction);
        using var entryBody = await client.GetByKeyAsync(catalog.Name, selection.Projection, key, ct);
        using var entry = await ParseJsonAsync(entryBody, ct);
        if (CheckSample(entry.RootElement, direction) != key)
            throw InvalidSelection();

        foreach (var name in selection.OptionalStrings)
            optional[name] = ReadOptionalState(entry.RootElement, name);
        return new(direction.Name, null, true, optional);
    }

    private static Guid CheckSample(JsonElement row, UnfODataProfile.Direction direction)
    {
        RequireObject(row);
        foreach (var (name, type) in direction.Catalog.Fields)
        {
            _ = type switch
            {
                "Edm.String" => (object?)OptionalString(row, name),
                "Edm.Guid" => OptionalKey(row, name),
                "Edm.Boolean" => RequiredFlag(row, name),
                _ => throw InvalidSelection()
            };
        }
        if (direction.TypeField is { } field
            && (RequiredFlag(row, "IsFolder") || OptionalString(row, field) != direction.TypeValue))
            throw InvalidSelection();
        return OptionalKey(row, "Ref_Key") ?? throw InvalidSelection();
    }

    private static OptionalFieldState ReadOptionalState(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out _))
            return OptionalFieldState.Missing;
        return OptionalString(row, name) switch
        {
            null => OptionalFieldState.Null,
            "" => OptionalFieldState.Empty,
            _ => OptionalFieldState.Present
        };
    }
}
