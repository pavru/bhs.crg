using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    IReadOnlyList<TransitionSchemaVersion> Schemas, IReadOnlyList<TransitionUnitGroup> Groups)
{
    public const string ContentStampPrefix = "n:";
    public IReadOnlyList<TransitionDecision> Decisions { get; init; } = [];
}
public sealed record TransitionDecision(Guid CardId, string Field, string Value, Guid? UnitId);

public sealed record TransitionSchemaVersion(Guid Id, string Name, DateTimeOffset Version);
public sealed record TransitionCard(Guid Id, Guid TypeId, string? Name, string Version, bool Archived, string Field)
{
    [JsonIgnore] public string? ContentStamp { get; init; }
}
public sealed record TransitionUnitCandidate(Guid Id, string? Name, string Version)
{
    [JsonIgnore] public string? ContentStamp { get; init; }
}
public sealed record TransitionUnitGroup(string Value, string State, IReadOnlyList<TransitionCard> Cards,
    IReadOnlyList<TransitionUnitCandidate> Candidates);

public sealed partial class CoreCatalogProjectionHandler : IRequestHandler<CoreCatalogTransitionQuery, CoreCatalogTransition>
{
    private static readonly JsonSerializerOptions DecisionJson = new() { Converters = { new DecisionJsonConverter() } };

    public async ValueTask<CoreCatalogTransition> Handle(CoreCatalogTransitionQuery query, CancellationToken cancellationToken)
    {
        var all = await types.GetAllAsync(cancellationToken);
        var byId = all.ToDictionary(type => type.Id);
        var (root, _) = Locate(query.Spec, all);
        if (root is null || !RoleResolution.IsDirectory(root)) return Unavailable(query.Spec);

        var nomenclature = RoleResolution.Role(FunctionalTag.RoleNomenclature, all);
        var nomenclatureRoots = nomenclature.Bearers.Where(RoleResolution.IsDirectory).ToArray();
        if (nomenclature.Bearers.Count == 0 && Locate(CoreRecordTypes.Nomenclature, all).Root is { } fallback
            && RoleResolution.IsDirectory(fallback))
            nomenclatureRoots = [fallback];

        // Исключаем семейства номенклатуры до сравнения написаний кода единиц.
        var materialTypes = nomenclatureRoots.SelectMany(type => RoleResolution.Family(type, all).Keys).ToHashSet();
        var unitDirectoryTypes = all.Where(type => !materialTypes.Contains(type.Id)).ToArray();
        var unitRoots = CoreDirectories.CompatibleRoots(unitDirectoryTypes, CoreRecordTypes.UnitCode).ToArray();
        var roots = DirectoryRoots(all, root.Id, unitRoots);
        roots.UnionWith(nomenclatureRoots.Select(type => type.Id));

        var affected = Family(root, all);
        var members = affected.Where(type => RoleResolution.IsDirectory(type)
            && CoreDirectories.NearestRoot(type, byId, roots) == root.Id).ToArray();
        var unitsByRoot = unitDirectoryTypes.ToLookup(type => CoreDirectories.NearestRoot(type, byId, roots));
        var unitFamilies = unitRoots.SelectMany(type => unitsByRoot[type.Id]).ToArray();
        var (unitRoot, ambiguousUnitRoot) = CoreDirectories.ChooseRoot(unitRoots, CoreRecordTypes.UnitCode, type => type.Code);

        // Общие справочники могли остаться за ИД после отложенной проекции. Их путь наследования нужен ядру.
        var sharedCatalogPath = members.Concat(unitFamilies.Where(RoleResolution.IsDirectory))
            .SelectMany(type => Ancestors(type, byId))
            .Select(type => type.Id).ToHashSet();
        var visible = all.Where(type => VisiblePath(type, byId, query.Access, sharedCatalogPath))
            .ToDictionary(type => type.Id);
        if (!visible.ContainsKey(root.Id)) return Unavailable(query.Spec);
        var visibleUnitRoot = unitRoot is not null && visible.ContainsKey(unitRoot.Id) ? unitRoot : null;

        var family = members.Where(type => visible.ContainsKey(type.Id)).OrderBy(type => type.Id).ToArray();
        var rows = (await ReadRowsAsync(family, cancellationToken)).OrderBy(row => row.Id).ToArray();
        var textPrimitives = await ReadTextPrimitivesAsync(cancellationToken);
        var visibleTypes = visible.Values.ToArray();
        // Сохранённая цель может принадлежать любому совместимому корню.
        var visibleUnitDirectoryTypes = unitFamilies.Where(type => visible.ContainsKey(type.Id)).ToArray();
        var (draft, _, reason) = Plan(query.Spec, root, visibleTypes, family, textPrimitives,
            (visibleUnitDirectoryTypes, visibleUnitRoot, ambiguousUnitRoot));
        draft?.Dispose();
        if (affected.Any(type => !visible.ContainsKey(type.Id)))
            reason = reason is null ? IncompleteFamily : $"{IncompleteFamily} {reason}";

        var canSelect = query.CanReadUnitCandidates && visibleUnitRoot is not null;
        var unitTypes = canSelect
            ? unitsByRoot[visibleUnitRoot!.Id].Where(type => RoleResolution.IsDirectory(type) && visible.ContainsKey(type.Id))
                .OrderBy(type => type.Id).ToArray()
            : [];
        var units = await ReadActiveUnitsAsync(unitTypes, cancellationToken);

        var fields = family.ToDictionary(type => type.Id, type =>
        {
            var tagged = CoreDirectories.TaggedKey(type, visibleTypes, FunctionalTag.NomenclatureUnit);
            return LegacyTextUnits(DocumentTypeSchemaReader.EffectiveFields(type.Id, visible), textPrimitives, tagged)
                .Select(field => field.Key).ToArray();
        });
        var groups = UnitGroups(rows, fields, units, canSelect);
        reason = ExplainTextUnitSelection(query, groups, reason, ambiguousUnitRoot, visibleUnitRoot is null);

        var schemas = family.Select(type => new TransitionSchemaVersion(type.Id, type.Name, type.UpdatedAt)).ToArray();
        var inputs = family.Concat(unitTypes).SelectMany(type => Ancestors(type, visible))
            .DistinctBy(type => type.Id).OrderBy(type => type.Id);
        return WithVersion(new(query.Spec.Code, root.Id, reason, canSelect, "", schemas, groups), inputs, rows, units);
    }

    private static string? ExplainTextUnitSelection(CoreCatalogTransitionQuery query, TransitionUnitGroup[] groups,
        string? reason, bool ambiguousRoot, bool unavailableRoot)
    {
        if (!query.CanReadUnitCandidates || groups.Length == 0 || !unavailableRoot) return reason;

        const string reconciliation = "требуется сверка со справочником.";
        if (reason?.Contains(reconciliation, StringComparison.OrdinalIgnoreCase) != true)
            reason = $"{reason} Для текстовых единиц {reconciliation}".TrimStart();

        var rootProblem = MissingTargetProblem(query.Spec, ambiguousRoot);
        return rootProblem is null || reason.Contains(rootProblem, StringComparison.Ordinal) ? reason : $"{reason} {rootProblem}";
    }

    private static CoreCatalogTransition Unavailable(ModuleTypeSpec spec) =>
        WithVersion(new(spec.Code, null, "Не найден доступный однозначный корень справочника.",
            false, "", [], []), [], [], []);

    private static HashSet<Guid> DirectoryRoots(IReadOnlyList<DocumentType> all, Guid rootId,
        IReadOnlyList<DocumentType> unitRoots)
    {
        string[] codes = [CoreRecordTypes.WorkTypeCode, CoreRecordTypes.WorkVariantCode,
            CoreRecordTypes.EmployeeCode];
        var roots = codes.SelectMany(code => CoreDirectories.CompatibleRoots(all, code))
            .Concat(unitRoots).Select(type => type.Id).ToHashSet();
        roots.Add(rootId);
        roots.UnionWith(all.Where(type => IsSharedLegacyDirectory(type)
            && (Same(type.Code, CoreRecordTypes.WorkTypeCode) || Same(type.Code, CoreRecordTypes.WorkVariantCode)))
            .Select(type => type.Id));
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

    private static bool VisiblePath(DocumentType type, IReadOnlyDictionary<Guid, DocumentType> byId,
        DataAccess access, IReadOnlySet<Guid> sharedCatalogPath)
    {
        foreach (var ancestor in Ancestors(type, byId))
        {
            if (ancestor.Visibility != TypeVisibility.Shared || !CanReadOwner(ancestor, access, sharedCatalogPath))
                return false;
            if (ancestor.ParentId is null) return true;
        }
        return false;
    }

    private static bool CanReadOwner(DocumentType type, DataAccess access, IReadOnlySet<Guid> sharedCatalogPath) =>
        TypeOwner.IsCore(type.Module) || Same(type.Module, "id") &&
            (access.EnabledModules.Contains("id") && access.Allows("id")
                || sharedCatalogPath.Contains(type.Id) && IsSharedLegacyDirectory(type));

    private static bool IsSharedLegacyDirectory(DocumentType type) =>
        Same(type.Module, "id") && type.EditLevel == SchemaEditLevel.Open
            && type.Visibility == TypeVisibility.Shared && RoleResolution.IsDirectory(type);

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
        var index = units.SelectMany(unit =>
            {
                var candidate = new TransitionUnitCandidate(unit.Id, unit.DisplayName, unit.Version)
                    { ContentStamp = DecisionContent(unit) };
                return unit.Aliases.Append(unit.DisplayName).Where(value => !string.IsNullOrWhiteSpace(value))
                    .Select(value => (Value: value!.Trim(), Unit: candidate));
            })
            .ToLookup(item => item.Value, item => item.Unit, StringComparer.OrdinalIgnoreCase);

        return rows.SelectMany(row => fields[row.CompositeTypeId]
                .Select(key => (Value: TextUnit(row.Data.RootElement, key), Row: row, Field: key)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .GroupBy(item => (Value: item.Value!, AmbiguousField: fields[item.Row.CompositeTypeId].Length > 1))
            .OrderBy(group => group.Key.Value, StringComparer.Ordinal).ThenBy(group => group.Key.AmbiguousField)
            .Select(group =>
            {
                var candidates = index[group.Key.Value.Trim()].DistinctBy(unit => unit.Id).ToArray();
                var state = candidates.Length switch
                {
                    _ when group.Key.AmbiguousField => "ambiguous-field",
                    _ when !canSelect => "unavailable",
                    0 => "missing",
                    1 => "unique",
                    _ => "ambiguous",
                };
                var cards = group.Select(item => new TransitionCard(item.Row.Id, item.Row.CompositeTypeId,
                    item.Row.DisplayName, item.Row.Version, item.Row.IsArchived, item.Field)
                {
                    ContentStamp = canSelect && !group.Key.AmbiguousField ? DecisionContent(item.Row) : null,
                }).ToArray();
                return new TransitionUnitGroup(group.Key.Value, state, cards, candidates);
            }).ToArray();
    }

    private static string? TextUnit(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static CoreCatalogTransition WithVersion(CoreCatalogTransition proposal, IEnumerable<DocumentType> types,
        IEnumerable<DomainObject> rows, IEnumerable<DomainObject> units)
        => proposal with { Version = Stamp(new
        {
            Proposal = proposal,
            Schemas = types.Select(type => new { type.Id, type.UpdatedAt }),
            Rows = rows.Select(row => new { row.Id, row.Version }),
            Units = units.Select(unit => new { unit.Id, unit.Version }),
        }) };

    private static string DecisionContent(DomainObject row) => CoreCatalogTransition.ContentStampPrefix + Stamp(new
    {
        row.CompositeTypeId, row.DisplayName, row.IsArchived, Data = row.Data.RootElement,
        Aliases = row.Aliases.Order(StringComparer.Ordinal),
    }, DecisionJson);

    private static string Stamp<T>(T value, JsonSerializerOptions? options = null) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, options)));

    private sealed class DecisionJsonConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.Clone();
        }

        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(property.Name);
                        Write(writer, property.Value, options);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in value.EnumerateArray()) Write(writer, item, options);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.Number:
                    writer.WriteRawValue(ExactNumber(value.GetRawText()));
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }

        // Keep the decimal coefficient and exponent without conversion to double or decimal.
        private static string ExactNumber(string number)
        {
            var parts = number.Split(['e', 'E'], 2);
            var exponent = parts.Length == 1 ? BigInteger.Zero : BigInteger.Parse(parts[1], CultureInfo.InvariantCulture);
            var mantissa = parts[0];
            var dot = mantissa.IndexOf('.');
            if (dot >= 0) exponent -= mantissa.Length - dot - 1;
            var coefficient = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('-', '0');
            if (coefficient.Length == 0) return "0";
            var digits = coefficient.TrimEnd('0');
            exponent += coefficient.Length - digits.Length;
            var sign = number[0] == '-' ? "-" : "";
            return $"{sign}{digits}e{exponent.ToString(CultureInfo.InvariantCulture)}";
        }
    }
}
