using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed record AssignmentWorkKind(Guid Id, bool RequiresLocation, bool RequiresMaterials,
    IReadOnlyList<AssignmentWorkVariant> Variants)
{
    internal static async Task<IReadOnlyDictionary<Guid, AssignmentWorkKind>> ReadAsync(
        IModuleWorkTypes types, IEnumerable<DailyAssignmentRow> rows, CancellationToken ct)
    {
        var ids = rows.Select(row => row.WorkTypeId).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, AssignmentWorkKind>();
        return ((await types.GetAsync(ids, ct)) ?? []).ToDictionary(type => type.Id, type => new AssignmentWorkKind(
            type.Id, type.RequiresLocation, type.RequiresMaterials,
            type.Variants.Where(v => !v.Archived).Select(v => new AssignmentWorkVariant(v.Id, v.Name)).ToArray()));
    }
}

internal sealed record AssignmentWorkVariant(Guid Id, string Name);
