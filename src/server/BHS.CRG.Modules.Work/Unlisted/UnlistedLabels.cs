using BHS.CRG.Domain.Schema;
using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed record UnlistedLabels(IReadOnlyDictionary<Guid, string> WorkTypes,
    IReadOnlyDictionary<Guid, string> WorkVariants, IReadOnlyDictionary<Guid, string> Units,
    IReadOnlyDictionary<Guid, string?> Materials)
{
    internal static async Task<UnlistedLabels> ReadAsync(IEnumerable<(Guid WorkType, Guid Unit, IEnumerable<Guid> Materials)> lines,
        IModuleWorkTypes workTypes, IModuleUnits units, IModuleCatalog catalog, CancellationToken ct)
    {
        var keys = lines.ToArray();
        var typeIds = keys.Select(key => key.WorkType).Where(id => id != Guid.Empty).Distinct().ToArray();
        var unitIds = keys.Select(key => key.Unit).Distinct().ToArray();
        var materialIds = keys.SelectMany(key => key.Materials).Distinct().ToArray();
        var types = typeIds.Length == 0 ? [] : await workTypes.GetAsync(typeIds, ct) ?? [];
        var measures = unitIds.Length == 0 ? [] : await units.GetAsync(unitIds, ct) ?? [];
        var materials = materialIds.Length == 0 ? [] : await catalog.RefsAsync(FunctionalTag.RoleNomenclature, materialIds, ct) ?? [];
        return new(types.ToDictionary(type => type.Id, type => type.DisplayName),
            types.SelectMany(type => type.Variants).ToDictionary(variant => variant.Id, variant => variant.Name),
            measures.ToDictionary(unit => unit.Id, unit => unit.Name), materials.ToDictionary(material => material.Id, material => material.DisplayName));
    }
}
