using System.Text.Json.Nodes;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.NonProject;

internal sealed record NonProjectReportView(
    Guid Id, Guid EmployeeId, DateOnly Date, string Shift, decimal? Hours, string? Note, string Status,
    string Version, DateTimeOffset WindowEndsAt, DateTimeOffset? SubmittedAt, int CurrentVersion,
    IReadOnlyList<NonProjectReportLineView> Lines, long Seq, DateTimeOffset UpdatedAt, string? EmployeeName,
    bool PeriodClosed, string? ReturnComment, IReadOnlyList<ReviewMarkDto> Marks,
    bool IsNonProject = true, bool Replayed = false, string? AppliedVersion = null);

internal sealed record NonProjectReportLineView(
    Guid Id, Guid? WorkTypeId, Guid? UnitId, string? Description, decimal? Volume, string? Comment, Guid? DailyAssignmentId,
    bool AssignmentCancelled, string? WorkTypeName, string? UnitName);

internal sealed class NonProjectReportViews(
    WorkDbContext db, IModuleEmployees employees, IModuleWorkTypes workTypes, IModuleUnits units, ReportPeriods periods, ReportReads reads)
{
    internal async Task<NonProjectReportView[]> ManyAsync(
        IReadOnlyList<Report> reports, CancellationToken ct, IReadOnlyDictionary<Guid, string>? versions = null)
    {
        var ids = reports.SelectMany(r => r.Lines).Select(l => l.DailyAssignmentId).OfType<Guid>().Distinct().ToArray();
        var cancelled = ids.Length == 0 ? [] : await db.DailyAssignmentDecisions.AsNoTracking()
            .Where(d => d.IsNonProject && d.Excluded && ids.Contains(d.Id)).Select(d => d.Id).ToArrayAsync(ct);
        if (reports.Count == 0) return [];
        var personIds = reports.Select(r => r.EmployeeId).Distinct().ToArray();
        var typeIds = reports.SelectMany(r => r.Lines).Select(l => l.WorkTypeId).OfType<Guid>().Distinct().ToArray();
        var people = (await employees.GetAsync(personIds, ct) ?? []).ToDictionary(x => x.Id, x => x.FullName);
        var types = typeIds.Length == 0 ? [] : await workTypes.GetAsync(typeIds, ct) ?? [];
        var names = types.ToDictionary(x => x.Id, x => x.DisplayName);
        var unitIds = reports.SelectMany(r => r.Lines).Select(l => l.UnitId).OfType<Guid>().Distinct().ToArray();
        var unitNames = (unitIds.Length == 0 ? [] : await units.GetAsync(unitIds, ct) ?? []).ToDictionary(x => x.Id, x => x.Name);
        var boundaries = await periods.CurrentAsync(ct);
        var returnIds = reports.Where(r => r.Status == ReportStatus.Returned).Select(r => r.Id).ToArray();
        // Идентификаторы уже прошли проверку охвата в пути чтения или записи.
        var viewer = ReportViewer.Of(ModuleReach.All) with { IsNonProject = true };
        var returns = await reads.LastReturnsAsync(viewer, returnIds, null, ct);
        var submitted = reports.Where(r => r.Status == ReportStatus.Submitted).Select(r => r.Id).ToArray();
        var editedMark = ReviewMarks.Of(ReviewMarks.EditedAfterSubmit)!;
        var changedMark = ReviewMarks.Of(ReviewMarks.AcceptedChanged)!;
        HashSet<Guid> edited = submitted.Length == 0 ? [] : await reads.NonProjectMarkedIdsAsync(viewer, submitted, editedMark, ct);
        HashSet<Guid> changed = submitted.Length == 0 ? [] : await reads.NonProjectMarkedIdsAsync(viewer, submitted, changedMark, ct);
        return reports.Select(r => new NonProjectReportView(
            r.Id, r.EmployeeId, r.Date, Report.ShiftCode(r.Shift), r.Hours, r.Note, Report.StatusCode(r.Status),
            versions?.GetValueOrDefault(r.Id) ?? db.VersionOf(r), r.WindowEndsAt, r.SubmittedAt, r.CurrentVersion,
            r.Lines.OrderBy(l => l.Position).Select(l => new NonProjectReportLineView(
                l.Id, l.WorkTypeId, l.UnitId, l.WorkDescription, l.Volume, l.Comment, l.DailyAssignmentId,
                l.DailyAssignmentId is { } id && cancelled.Contains(id),
                l.WorkTypeId is { } type ? names.GetValueOrDefault(type) : null,
                l.UnitId is { } unit ? unitNames.GetValueOrDefault(unit) : null)).ToArray(),
            r.Seq, r.UpdatedAt, people.GetValueOrDefault(r.EmployeeId), ReportPeriods.IsClosed(boundaries, r),
            returns.GetValueOrDefault(r.Id)?.Comment,
            [.. edited.Contains(r.Id) ? new[] { editedMark.Dto } : [],
             .. changed.Contains(r.Id) ? new[] { changedMark.Dto } : []])).ToArray();
    }

    internal async Task<object[]> JournalAsync(IReadOnlyList<ReportJournalEntry> entries, CancellationToken ct)
    {
        var journal = entries.OrderBy(entry => entry.Seq)
            .Select(entry => (Entry: entry, Changes: JsonNode.Parse(entry.Changes)!.AsArray())).ToArray();
        var all = journal.SelectMany(item => item.Changes.OfType<JsonObject>()).ToArray();
        var typeIds = References(all, "workTypeId");
        var unitIds = References(all, "unitId");
        var typeNames = (typeIds.Length == 0 ? [] : await workTypes.GetAsync(typeIds, ct) ?? [])
            .ToDictionary(type => type.Id, type => type.DisplayName);
        var unitNames = (unitIds.Length == 0 ? [] : await units.GetAsync(unitIds, ct) ?? [])
            .ToDictionary(unit => unit.Id, unit => unit.Name);

        // Применяем журнал по порядку, чтобы назвать строку в том виде,
        // в каком она существовала во время правки, даже если позже её удалили.
        var lines = new Dictionary<string, JournalLine>();
        var result = new List<object>(journal.Length);
        foreach (var (entry, changes) in journal)
        {
            foreach (var group in changes.OfType<JsonObject>().GroupBy(change => change["line"]?.GetValue<string>()))
            {
                if (group.Key is not { } id) continue;
                var before = lines.GetValueOrDefault(id) ?? new JournalLine();
                var after = before;
                foreach (var change in group)
                {
                    var value = change["after"];
                    after = change["field"]?.GetValue<string>() switch
                    {
                        "position" => after with { Position = value?.GetValue<int>() },
                        "workTypeId" => after with { WorkTypeId = ReferenceId(value) },
                        "workDescription" => after with { Description = value?.GetValue<string>() },
                        _ => after,
                    };
                    var names = change["field"]?.GetValue<string>() switch
                    {
                        "workTypeId" => typeNames,
                        "unitId" => unitNames,
                        _ => null,
                    };
                    if (names is not null)
                    {
                        change["beforeLabel"] = ReferenceName(change["before"], names);
                        change["afterLabel"] = ReferenceName(value, names);
                    }
                }
                var atEdit = after.Position is null ? before : after;
                var name = atEdit.Description ?? (atEdit.WorkTypeId is { } type ? typeNames.GetValueOrDefault(type) : null);
                foreach (var change in group)
                {
                    change["lineNumber"] = atEdit.Position + 1;
                    change["lineTitle"] = name;
                }
                if (after.Position is not null) lines[id] = after;
                else lines.Remove(id);
            }
            result.Add(ReportJournalView.Of(entry, changes, changes.Count != 0));
        }
        return result.ToArray();
    }

    private static Guid[] References(IEnumerable<JsonObject> changes, string field) =>
        changes.Where(change => change["field"]?.GetValue<string>() == field)
            .SelectMany(change => new[] { ReferenceId(change["before"]), ReferenceId(change["after"]) })
            .OfType<Guid>().Distinct().ToArray();

    private static Guid? ReferenceId(JsonNode? value) => Guid.TryParse(value?.GetValue<string>(), out var id) ? id : null;

    private static string? ReferenceName(JsonNode? value, IReadOnlyDictionary<Guid, string> names) =>
        ReferenceId(value) is { } id ? names.GetValueOrDefault(id) : null;

    private sealed record JournalLine(int? Position = null, Guid? WorkTypeId = null, string? Description = null);
}
