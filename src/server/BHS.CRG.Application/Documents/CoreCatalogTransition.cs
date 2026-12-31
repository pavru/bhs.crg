using System.Security.Cryptography;
using System.Text.Json;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using Mediator;

namespace BHS.CRG.Application.Documents;

public sealed record CoreCatalogTransitionQuery(ModuleTypeSpec Spec, DataAccess Access, bool CanReadUnitCandidates)
    : IRequest<CoreCatalogTransition>;

public sealed record CoreCatalogTransition(
    string Catalog, Guid? RootId, string? Reason, bool CanSelectUnits, string Version,
    IReadOnlyList<TransitionSchemaVersion> Schemas, IReadOnlyList<TransitionUnitGroup> Groups);

public sealed record TransitionSchemaVersion(Guid Id, string Name, DateTimeOffset Version);
public sealed record TransitionCard(Guid Id, Guid TypeId, string? Name, string Version, bool Archived, string Field);
public sealed record TransitionUnitCandidate(Guid Id, string? Name);
public sealed record TransitionUnitGroup(string Value, string State, IReadOnlyList<TransitionCard> Cards,
    IReadOnlyList<TransitionUnitCandidate> Candidates);

public sealed partial class CoreCatalogProjectionHandler : IRequestHandler<CoreCatalogTransitionQuery, CoreCatalogTransition>
{
    public async ValueTask<CoreCatalogTransition> Handle(CoreCatalogTransitionQuery query, CancellationToken ct)
    {
        var all = await types.GetAllAsync(ct);
        var byId = all.ToDictionary(type => type.Id);
        var visible = all.Where(type => VisiblePath(type, byId, query.Access)).ToDictionary(type => type.Id);
        var (root, _) = Locate(query.Spec, all);
        if (root is null || !visible.ContainsKey(root.Id) || !RoleResolution.IsDirectory(root))
            return WithVersion(new(query.Spec.Code, null, "Не найден доступный однозначный корень справочника.",
                false, "", [], []), [], [], []);

        var roots = DirectoryRoots(all, root.Id);
        var family = Family(root, all)
            .Where(type => visible.ContainsKey(type.Id) && RoleResolution.IsDirectory(type)
                && CoreDirectories.NearestRoot(type, byId, roots) == root.Id)
            .OrderBy(type => type.Id).ToArray();
        var rows = (await ReadRowsAsync(family, ct)).OrderBy(row => row.Id).ToArray();
        var textPrimitives = await ReadTextPrimitivesAsync(ct);
        var visibleTypes = visible.Values.ToArray();
        var (draft, _, reason) = Plan(query.Spec, root, visibleTypes, family, textPrimitives);
        draft?.Dispose();

        var unitRoot = query.CanReadUnitCandidates ? CoreDirectories.Root(all, CoreRecordTypes.UnitCode).Type : null;
        var canSelect = unitRoot is not null && visible.ContainsKey(unitRoot.Id);
        var unitTypes = canSelect
            ? CoreDirectories.SystemFamily(all, CoreRecordTypes.UnitCode, unitRoot!.Id).Values
                .Where(type => visible.ContainsKey(type.Id)).OrderBy(type => type.Id).ToArray()
            : [];
        var units = await ReadActiveUnitsAsync(unitTypes, ct);

        var fields = family.ToDictionary(type => type.Id, type =>
        {
            var tagged = CoreDirectories.TaggedKey(type, visibleTypes, FunctionalTag.NomenclatureUnit);
            return LegacyTextUnits(DocumentTypeSchemaReader.EffectiveFields(type.Id, visible), textPrimitives, tagged)
                .Select(field => field.Key).ToArray();
        });
        var groups = UnitGroups(rows, fields, units, canSelect);
        var schemas = family.Select(type => new TransitionSchemaVersion(type.Id, type.Name, type.UpdatedAt)).ToArray();
        var inputs = family.Concat(unitTypes).SelectMany(type => Ancestors(type, visible))
            .DistinctBy(type => type.Id).OrderBy(type => type.Id);
        return WithVersion(new(query.Spec.Code, root.Id, reason, canSelect, "", schemas, groups), inputs, rows, units);
    }

    private static HashSet<Guid> DirectoryRoots(IReadOnlyList<DocumentType> all, Guid rootId)
    {
        string[] codes = [CoreRecordTypes.WorkTypeCode, CoreRecordTypes.WorkVariantCode,
            CoreRecordTypes.EmployeeCode, CoreRecordTypes.UnitCode];
        var roots = codes.SelectMany(code => CoreDirectories.CompatibleRoots(all, code))
            .Select(type => type.Id).ToHashSet();
        roots.Add(rootId);
        if (Locate(CoreRecordTypes.Nomenclature, all).Root is { } nomenclature) roots.Add(nomenclature.Id);
        return roots;
    }

    private async Task<DomainObject[]> ReadActiveUnitsAsync(DocumentType[] unitTypes, CancellationToken ct)
    {
        if (unitTypes.Length == 0) return [];
        var ids = unitTypes.Select(type => type.Id).ToArray();
        var units = await objects.FindAsync(row => ids.Contains(row.CompositeTypeId) && row.Facet == null
            && row.ScopeLevel == CatalogScope.System && row.ScopeId == null && row.ArchivedAt == null, ct);
        return units.OrderBy(row => row.DisplayName, StringComparer.Ordinal).ThenBy(row => row.Id).ToArray();
    }

    private static bool VisiblePath(DocumentType type, IReadOnlyDictionary<Guid, DocumentType> byId, DataAccess access)
    {
        foreach (var ancestor in Ancestors(type, byId))
        {
            if (ancestor.Visibility != TypeVisibility.Shared) return false;
            if (!TypeOwner.IsCore(ancestor.Module) &&
                (!Same(ancestor.Module, "id") || !access.EnabledModules.Contains("id") || !access.Allows("id")))
                return false;
            if (ancestor.ParentId is null) return true;
        }
        return false;
    }

    private static IEnumerable<DocumentType> Ancestors(DocumentType type, IReadOnlyDictionary<Guid, DocumentType> byId)
    {
        DocumentType? current = type;
        for (var depth = 0; current is not null && depth <= 32; depth++)
        {
            yield return current;
            current = current.ParentId is { } parent ? byId.GetValueOrDefault(parent) : null;
        }
    }

    private static TransitionUnitGroup[] UnitGroups(IEnumerable<DomainObject> rows, Dictionary<Guid, string[]> fields,
        IEnumerable<DomainObject> units, bool canSelect)
    {
        var index = units.SelectMany(unit => unit.Aliases.Append(unit.DisplayName)
                .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => (Value: value!.Trim(), Unit: unit)))
            .ToLookup(item => item.Value, item => item.Unit, StringComparer.OrdinalIgnoreCase);

        return rows.SelectMany(row => fields[row.CompositeTypeId]
                .Select(key => (Value: TextUnit(row.Data.RootElement, key), Row: row, Field: key)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .GroupBy(item => (Value: item.Value!, AmbiguousField: fields[item.Row.CompositeTypeId].Length > 1))
            .OrderBy(group => group.Key.Value, StringComparer.Ordinal).ThenBy(group => group.Key.AmbiguousField)
            .Select(group =>
            {
                var candidates = index[group.Key.Value.Trim()].DistinctBy(unit => unit.Id)
                    .Select(unit => new TransitionUnitCandidate(unit.Id, unit.DisplayName)).ToArray();
                var state = group.Key.AmbiguousField ? "ambiguous-field" : !canSelect ? "unavailable"
                    : candidates.Length switch { 0 => "missing", 1 => "unique", _ => "ambiguous" };
                var cards = group.Select(item => new TransitionCard(item.Row.Id, item.Row.CompositeTypeId,
                    item.Row.DisplayName, item.Row.Version, item.Row.IsArchived, item.Field)).ToArray();
                return new TransitionUnitGroup(group.Key.Value, state, cards, candidates);
            }).ToArray();
    }

    private static string? TextUnit(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static CoreCatalogTransition WithVersion(CoreCatalogTransition proposal, IEnumerable<DocumentType> types,
        IEnumerable<DomainObject> rows, IEnumerable<DomainObject> units)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Proposal = proposal,
            Schemas = types.Select(type => new { type.Id, type.UpdatedAt }),
            Rows = rows.Select(row => new { row.Id, row.Version }),
            Units = units.Select(unit => new { unit.Id, unit.Version }),
        });
        return proposal with { Version = Convert.ToHexStringLower(SHA256.HashData(input)) };
    }
}
