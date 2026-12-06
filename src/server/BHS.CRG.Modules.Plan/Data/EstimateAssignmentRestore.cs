using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Domain.Common;

namespace BHS.CRG.Modules.Plan.Data;

internal static class EstimateAssignmentRestore
{
    private const string Assignments = "estimate_work_assignments";

    internal static async Task PrepareAsync(DbTransaction transaction, IDictionary<string, JsonElement[]> tables,
        CancellationToken ct)
    {
        if (!tables.TryGetValue("estimate_rows", out var rows) || rows.Length == 0) return;
        var stored = tables.TryGetValue(Assignments, out var fromCopy);
        var present = (fromCopy ?? []).Select(x => x.GetProperty("row_id").GetGuid()).ToHashSet();
        var legacy = rows.Where(x => !present.Contains(x.GetProperty("id").GetGuid())).ToArray();
        if (legacy.Length == 0) return;
        var existing = await ExistingAsync(transaction, legacy.Select(x => x.GetProperty("id").GetGuid()).ToArray(), ct);
        var sourceIds = new Dictionary<Guid, Guid>();
        var backfilled = new List<JsonElement>();
        foreach (var row in legacy)
        {
            var id = row.GetProperty("id").GetGuid();
            if (existing.TryGetValue(id, out var saved))
            {
                if (!Compatible(row, saved))
                    throw new ConflictException(
                        $"Копия содержит строку сметы {id} с другим сопоставлением. Текущие назначения сохранены, восстановление отменено.");
                sourceIds[id] = saved.Id;
                continue;
            }

            if (stored || (row.TryGetProperty("kind", out var kind) && kind.GetString() != "Work") || !HasValue(row, "plan_item_id")
                || !HasValue(row, "work_type_id") || !HasValue(row, "unit_id")
                || Decimal(row, "factor") is not > 0m)
                continue;
            backfilled.Add(JsonSerializer.SerializeToElement(new
            {
                id,
                row_id = id,
                work_type_id = row.GetProperty("work_type_id"),
                unit_id = row.GetProperty("unit_id"),
                plan_item_id = row.GetProperty("plan_item_id"),
                is_primary = true,
                mode = "Factor",
                factor = row.GetProperty("factor"),
                volume = Decimal(row, "volume"),
            }));
            sourceIds[id] = id;
        }

        if (backfilled.Count > 0) tables[Assignments] = [.. (fromCopy ?? []), .. backfilled];
        if (!stored && sourceIds.Count > 0 && tables.TryGetValue("schedule_works", out var works))
            tables["schedule_works"] = [.. works.Select(x => WithAssignment(x, sourceIds))];
    }

    private static JsonElement WithAssignment(JsonElement work, IReadOnlyDictionary<Guid, Guid> ids)
    {
        var item = JsonNode.Parse(work.GetRawText())!.AsObject();
        var id = GuidOrNull(work, "source_row_id");
        item["source_assignment_id"] = id is { } row && ids.TryGetValue(row, out var assignment)
            ? JsonValue.Create(assignment) : null;
        return JsonSerializer.SerializeToElement(item);
    }

    private static bool Compatible(JsonElement row, Existing saved) =>
        saved.Item is null
            ? !HasValue(row, "plan_item_id")
            : GuidOrNull(row, "work_type_id") == saved.Work && GuidOrNull(row, "unit_id") == saved.Unit
                && GuidOrNull(row, "plan_item_id") == saved.Item && Decimal(row, "factor") == saved.Factor
                && Decimal(row, "volume") == saved.Volume;

    private static bool HasValue(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null;
    private static Guid? GuidOrNull(JsonElement row, string property) =>
        HasValue(row, property) ? row.GetProperty(property).GetGuid() : null;
    private static decimal? Decimal(JsonElement row, string property) =>
        HasValue(row, property) ? row.GetProperty(property).GetDecimal() : null;

    private sealed record Existing(Guid Id, Guid Work, Guid Unit, Guid? Item, decimal? Factor, decimal? Volume);

    private static async Task<Dictionary<Guid, Existing>> ExistingAsync(DbTransaction tx, Guid[] rows, CancellationToken ct)
    {
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT assignment.row_id, assignment.id, assignment.work_type_id, assignment.unit_id,
                source.plan_item_id, source.factor, source.volume
            FROM plan.estimate_work_assignments AS assignment
            JOIN plan.estimate_rows AS source ON source.id = assignment.row_id
            WHERE assignment.is_primary AND assignment.row_id = ANY(@rows)
            """;
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "rows";
        parameter.Value = rows;
        cmd.Parameters.Add(parameter);
        var result = new Dictionary<Guid, Existing>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetGuid(0), new Existing(reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6)));
        return result;
    }
}
