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
        // Старые скалярные поля и новый JSON описывают одно правило и восстанавливаются вместе.
        if (tables.TryGetValue("rate_matches", out var matches))
            tables["rate_matches"] = [.. matches.Select(match => match.TryGetProperty("assignment_template", out _)
                ? match : WithProperty(match, "assignment_template", null))];

        if (tables.TryGetValue(Assignments, out var savedAssignments) && savedAssignments.Length > 0)
            await MergeAssignmentsAsync(transaction, tables, savedAssignments, ct);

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

    private static async Task MergeAssignmentsAsync(DbTransaction tx, IDictionary<string, JsonElement[]> tables,
        JsonElement[] saved, CancellationToken ct)
    {
        var rowIds = saved.Select(x => x.GetProperty("row_id").GetGuid()).Distinct().ToArray();
        var current = await CurrentAssignmentsAsync(tx, rowIds, ct);
        if (current.Count == 0) return;

        var restored = new List<JsonElement>(saved.Length);
        var mappedIds = new Dictionary<Guid, Guid>();
        var primary = new Dictionary<Guid, Guid>();
        foreach (var item in saved)
        {
            var row = item.GetProperty("row_id").GetGuid();
            var kind = item.GetProperty("work_type_id").GetGuid();
            var fromCopy = item.GetProperty("id").GetGuid();
            var target = current.TryGetValue((row, kind), out var active) ? active.GetProperty("id").GetGuid() : fromCopy;
            if (fromCopy != target) mappedIds.Add(fromCopy, target);
            restored.Add(fromCopy == target ? item : WithProperty(item, "id", JsonValue.Create(target)));
            if (item.GetProperty("is_primary").GetBoolean()) primary.Add(row, target);
        }

        // Назначения, появившиеся после копии, сохраняются. Роль основного возвращается назначению из копии.
        var inCopy = restored.Select(x => x.GetProperty("id").GetGuid()).ToHashSet();
        foreach (var item in current.Values)
        {
            var id = item.GetProperty("id").GetGuid();
            if (item.GetProperty("is_primary").GetBoolean() && !inCopy.Contains(id)
                && primary.ContainsKey(item.GetProperty("row_id").GetGuid()))
                restored.Add(WithProperty(item, "is_primary", JsonValue.Create(false)));
        }
        tables[Assignments] = [.. restored];

        if (mappedIds.Count > 0 && tables.TryGetValue("schedule_works", out var works))
            tables["schedule_works"] = [.. works.Select(work =>
                GuidOrNull(work, "source_assignment_id") is { } source && mappedIds.TryGetValue(source, out var target)
                    ? WithProperty(work, "source_assignment_id", JsonValue.Create(target)) : work)];
    }

    private static async Task<Dictionary<(Guid Row, Guid Work), JsonElement>> CurrentAssignmentsAsync(
        DbTransaction tx, Guid[] rows, CancellationToken ct)
    {
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT assignment.row_id, assignment.work_type_id, to_jsonb(assignment)
            FROM plan.estimate_work_assignments AS assignment
            WHERE assignment.row_id = ANY(@rows)
            ORDER BY assignment.id FOR UPDATE
            """;
        AddRows(cmd, rows);
        var result = new Dictionary<(Guid Row, Guid Work), JsonElement>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            using var json = JsonDocument.Parse(reader.GetString(2));
            result.Add((reader.GetGuid(0), reader.GetGuid(1)), json.RootElement.Clone());
        }
        return result;
    }

    private static JsonElement WithAssignment(JsonElement work, IReadOnlyDictionary<Guid, Guid> ids)
    {
        var id = GuidOrNull(work, "source_row_id");
        var value = id is { } row && ids.TryGetValue(row, out var assignment) ? JsonValue.Create(assignment) : null;
        return WithProperty(work, "source_assignment_id", value);
    }

    private static JsonElement WithProperty(JsonElement record, string property, JsonNode? value)
    {
        var item = JsonNode.Parse(record.GetRawText())!.AsObject();
        item[property] = value;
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
        AddRows(cmd, rows);
        var result = new Dictionary<Guid, Existing>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetGuid(0), new Existing(reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6)));
        return result;
    }

    private static void AddRows(DbCommand cmd, Guid[] rows)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "rows";
        parameter.Value = rows;
        cmd.Parameters.Add(parameter);
    }
}
