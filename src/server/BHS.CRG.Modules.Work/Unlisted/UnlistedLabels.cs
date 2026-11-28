using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed record UnlistedLabels(IReadOnlyDictionary<Guid, string> WorkTypes,
    IReadOnlyDictionary<Guid, string> WorkVariants, IReadOnlyDictionary<Guid, string> Units)
{
    internal static async Task<UnlistedLabels> ReadAsync(IEnumerable<(Guid WorkType, Guid Unit)> lines,
        IModuleWorkTypes workTypes, IModuleUnits units, CancellationToken ct)
    {
        var keys = lines.ToArray();
        var typeIds = keys.Select(key => key.WorkType).Where(id => id != Guid.Empty).Distinct().ToArray();
        var unitIds = keys.Select(key => key.Unit).Distinct().ToArray();
        var types = typeIds.Length == 0 ? [] : await workTypes.GetAsync(typeIds, ct) ?? [];
        var measures = unitIds.Length == 0 ? [] : await units.GetAsync(unitIds, ct) ?? [];
        return new(types.ToDictionary(type => type.Id, type => type.DisplayName),
            types.SelectMany(type => type.Variants).ToDictionary(variant => variant.Id, variant => variant.Name),
            measures.ToDictionary(unit => unit.Id, unit => unit.Name));
    }
}
