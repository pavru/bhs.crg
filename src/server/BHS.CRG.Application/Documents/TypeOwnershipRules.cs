using System.Text.Json;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

/// <summary>На что тип опирается: один родитель или одно вложенное поле.</summary>
/// <param name="TypeId">Тип, без которого этот тип не описать.</param>
/// <param name="Where">Место опоры словами: «родитель» или «поле «Наименование»».</param>
public record TypeSupport(Guid TypeId, string Where);

/// <summary>
/// Правило ТЗ CORE-30: **всё, от чего наследуется или на что опирается тип ядра, принадлежит
/// ядру.** Иначе при выключенном модуле тип ядра остался бы без родителя или без вложенного типа —
/// то есть неописуемым, хотя сам никуда не делся.
///
/// Обобщение то же самое для модулей (CORE-2, CORE-34): опираться можно на ядро и на СВОИ типы.
/// Опора модуля на чужой модуль — та же поломка, только отложенная до дня, когда чужой модуль
/// выключат.
///
/// ⚠️ **Что считается опорой, а что нет.** Опора — родитель и ВЛОЖЕНИЕ (<c>complex</c>,
/// <c>array</c>): без них форму типа не описать. Документная ссылка (<c>doc-ref</c>,
/// <c>doc-array</c>) опорой НЕ считается: это указатель на документ, то есть на данные. Пропади
/// тип по ту сторону такой ссылки — поле нечем заполнить, но сам тип описан полностью и
/// печатается. Разница не косметическая: по буквальному чтению («на что ссылается») ядру
/// достались бы документные типы исполнительной документации — через поле профиля раздела и
/// приказ подписанта, — и признак владельца перестал бы что-либо значить ровно там, ради чего
/// заводится.
/// </summary>
public static class TypeOwnershipRules
{
    /// <summary>Виды полей, которые ВКЛЮЧАЮТ чужой тип в форму этого.</summary>
    private static readonly HashSet<string> Embedding = new(StringComparer.OrdinalIgnoreCase)
        { "complex", "array" };

    private static readonly HashSet<string> ReferenceKinds = new(StringComparer.OrdinalIgnoreCase)
        { "complex", "array", "doc-ref", "doc-array" };

    /// <summary>Опоры типа: родитель и вложенные типы его собственной схемы.</summary>
    public static IReadOnlyList<TypeSupport> SupportsOf(DocumentType type)
    {
        var supports = new List<TypeSupport>();
        if (type.ParentId is { } parent) supports.Add(new TypeSupport(parent, "родитель"));
        CollectEmbedded(type.Schema.RootElement, supports);
        return supports;
    }

    /// <summary>Цели ссылок в корневых и сгруппированных объявлениях полей в любом формате UUID.</summary>
    public static IEnumerable<Guid> ReferencedTypeIds(JsonElement schema)
    {
        foreach (var field in LocalFields(schema).Concat(GroupFields(schema)))
            if (!string.IsNullOrEmpty(field.GetProperty("key").GetString())
                && TypeIdOf(field, ReferenceKinds) is { } id)
                yield return id;
    }

    internal static IEnumerable<Guid> SchemaReferences(
        DocumentType type, JsonDocument? previous, IReadOnlyList<DocumentType> currentTypes)
    {
        var old = previous is null ? [] : ReferencedTypeIds(previous.RootElement);
        var known = currentTypes.Select(candidate => candidate.Id).ToHashSet();
        // Уже оборванная ссылка может остаться при правке другого поля.
        return ReferencedTypeIds(type.Schema.RootElement)
            .Except(old.Where(id => !known.Contains(id)))
            .Where(id => id != type.Id);
    }

    internal static bool DeclaresSystemOnecKey(DocumentType type) => SystemCatalogFields(type).Count > 0;

    private static IReadOnlyList<JsonElement> SystemCatalogFields(DocumentType type)
    {
        if (!TypeOwner.IsCore(type.Module) || type.EditLevel != SchemaEditLevel.Extendable) return [];
        var fields = LocalFields(type.Schema.RootElement)
            .Where(field => field.TryGetProperty(SchemaFieldOrigin.Property, out var origin)
                && origin.ValueKind == JsonValueKind.String && origin.GetString() == SchemaFieldOrigin.Module)
            .ToArray();
        return fields.Any(field => field.GetProperty("key").GetString() == CoreRecordTypes.OnecKey
            && field.TryGetProperty(SchemaFieldLock.Property, out var locked) && locked.ValueKind == JsonValueKind.True)
            ? fields : [];
    }

    // Один расчёт для редактора, схемы, миграции ключей и аудита подтипов.
    public static IReadOnlySet<string> ProtectedInheritedFieldKeys(
        DocumentType type, IReadOnlyDictionary<Guid, DocumentType> byId)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<Guid> { type.Id };
        for (var current = type.ParentId; current is { } id && visited.Add(id) && byId.TryGetValue(id, out var ancestor);
             current = ancestor.ParentId)
            keys.UnionWith(SystemCatalogFields(ancestor).Select(field => field.GetProperty("key").GetString()!));
        return keys;
    }

    internal static IEnumerable<string> InheritanceProblems(DocumentType saving, IReadOnlyList<DocumentType> all)
    {
        var before = all.ToDictionary(type => type.Id);
        var after = new Dictionary<Guid, DocumentType>(before) { [saving.Id] = saving };
        var family = after.Values.Where(type => DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, saving.Id, after));
        foreach (var member in family)
        {
            var problems = FieldProblems(member, after).ToArray();
            if (problems.Length == 0) continue;
            var savedProblems = before.TryGetValue(member.Id, out var saved) ? FieldProblems(saved, before) : [];
            var previous = savedProblems.ToDictionary(problem => (problem.Key, problem.Kind), problem => problem.Declarations);
            // Старые нарушения можно устранять по одному. Прежнее локальное объявление должно остаться тем же.
            var changed = problems.Where(problem => !previous.TryGetValue((problem.Key, problem.Kind), out var declarations)
                || !SameDeclarations(declarations, problem.Declarations));
            foreach (var key in changed.Select(problem => problem.Key).Distinct())
                yield return $"Подтип «{member.Name}» не может переопределять или исключать системное поле «{key}».";
        }
    }

    private enum InheritanceProblem { DeclaredLocally, ExcludedLocally, Missing }

    private static bool SameDeclarations(JsonElement[] before, JsonElement[] after) =>
        before.Length == after.Length && before.Zip(after, JsonElement.DeepEquals).All(equal => equal);

    private static IEnumerable<(string Key, InheritanceProblem Kind, JsonElement[] Declarations)> FieldProblems(
        DocumentType type, IReadOnlyDictionary<Guid, DocumentType> byId)
    {
        var protectedKeys = ProtectedInheritedFieldKeys(type, byId);
        if (protectedKeys.Count == 0) yield break;
        var schema = type.Schema.RootElement;
        var own = LocalFields(schema).ToLookup(field => field.GetProperty("key").GetString()!, StringComparer.Ordinal);
        var excluded = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("excludedFields", out var entries)
            && entries.ValueKind == JsonValueKind.Array
            ? entries.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String)
                .Select(entry => entry.GetString()!).ToHashSet()
            : [];
        var effective = DocumentTypeSchemaReader.EffectiveFields(type.Id, byId).Select(field => field.Key).ToHashSet();
        foreach (var key in protectedKeys)
        {
            if (own.Contains(key)) yield return (key, InheritanceProblem.DeclaredLocally, own[key].ToArray());
            if (excluded.Contains(key)) yield return (key, InheritanceProblem.ExcludedLocally, []);
            if (!effective.Contains(key)) yield return (key, InheritanceProblem.Missing, []);
        }
    }

    private static IEnumerable<JsonElement> LocalFields(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("fields", out var fields)
            && fields.ValueKind == JsonValueKind.Array
            ? fields.EnumerateArray().Where(field => field.ValueKind == JsonValueKind.Object
                && field.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
            : [];

    private static IEnumerable<JsonElement> GroupFields(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("groups", out var groups)
            && groups.ValueKind == JsonValueKind.Array
            ? groups.EnumerateArray().SelectMany(LocalFields)
            : [];

    /// <summary>
    /// Чем нарушено правило — словами, готовыми к показу человеку. Пусто — нарушений нет.
    /// </summary>
    /// <param name="byId">Все типы; опора, которой нет в словаре, пропускается — её отсутствие
    /// ловится другими проверками, и выдавать за нарушение прав чужую поломку незачем.</param>
    /// <param name="onlySupport">Проверять только опору на этот тип. Нужно, чтобы правка одного
    /// типа не спотыкалась о ЧУЖОЕ расхождение, уже лежащее в базе (например, приехавшее чужой
    /// копией): иначе один застарелый разлад запирает правки не связанных с ним типов, и чинить
    /// его остаётся правкой базы руками. Найдено ревью PR #1002.</param>
    public static IReadOnlyList<string> Violations(
        DocumentType type, IReadOnlyDictionary<Guid, DocumentType> byId, Guid? onlySupport = null)
    {
        var problems = new List<string>();
        foreach (var support in SupportsOf(type))
        {
            if (onlySupport is { } only && support.TypeId != only) continue;
            if (!byId.TryGetValue(support.TypeId, out var target)) continue;
            if (Allows(type.Module, target.Module)) continue;
            problems.Add(
                $"тип «{type.Name}» принадлежит {OwnerWords(type.Module)}, а его {support.Where} — " +
                $"тип «{target.Name}» — принадлежит {OwnerWords(target.Module)}");
        }
        return problems;
    }

    /// <summary>Опора разрешена на ядро и на своего владельца.</summary>
    public static bool Allows(string owner, string supportOwner)
        => TypeOwner.IsCore(supportOwner)
           || string.Equals(owner, supportOwner, StringComparison.OrdinalIgnoreCase);

    public static string OwnerWords(string module) => TypeOwner.IsCore(module) ? "ядру" : $"модулю «{module}»";

    /// <summary>
    /// Собирает <c>typeId</c> вложенных полей. Обход идёт по всему дереву схемы, а не только по
    /// верхнему <c>fields</c>: поля лежат ещё и в группах и в переопределениях, и список,
    /// пропустивший одно место, выглядел бы исчерпывающим, не будучи им.
    /// </summary>
    private static void CollectEmbedded(JsonElement node, List<TypeSupport> into)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray()) CollectEmbedded(item, into);
                break;
            case JsonValueKind.Object:
                if (TypeIdOf(node, Embedding) is { } id)
                {
                    var key = node.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
                        ? k.GetString() : null;
                    into.Add(new TypeSupport(id, key is null ? "вложенное поле" : $"поле «{key}»"));
                }
                foreach (var property in node.EnumerateObject()) CollectEmbedded(property.Value, into);
                break;
        }
    }

    private static Guid? TypeIdOf(JsonElement field, HashSet<string> kinds) =>
        field.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String
        && kinds.Contains(kind.GetString() ?? "")
        && field.TryGetProperty("typeId", out var target) && target.ValueKind == JsonValueKind.String
        && Guid.TryParse(target.GetString(), out var id)
            ? id : null;
}
