using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using Mediator;

namespace BHS.CRG.Application.Documents;

/// <summary>Системное поле в объявлении модуля — то же, что <c>ModuleSystemField</c>, но в словах ядра.</summary>
/// <param name="Target">
/// КОД типа-цели для поля, которое на другой тип ссылается (issue #963), — или <c>null</c> у поля,
/// которое хранит значение само.
///
/// <para>По коду, а не по <c>Guid</c>, и по той же причине, что у <see cref="ModuleTypeSpec.Parent" />:
/// идентификатор в каждой установке свой, а код постоянен (ТЗ TYPE-6). Без этого справочник видов
/// работ нельзя было объявить вовсе: единица измерения у него обязательна по ТЗ CORE-8, а
/// объявить её кодом было нечем — и она осталась бы ручной работой администратора, без единого
/// сторожа.</para>
///
/// <para><c>complex</c> разрешается в реестре составных типов, <c>enum</c> и <c>primitive</c>
/// в соответствующих реестрах типов полей.</para>
/// </param>
/// <param name="TargetRole">
/// Цель РОЛЬЮ (ТЗ CORE-20.4, issue #1101) — тэг типа, который несёт справочник: поле целится в
/// единственного носителя роли, как бы тот ни назывался. Для справочников, которые заводит человек:
/// кода «Организация» на новой установке нет, а на действующей его могли назвать иначе.
/// Взаимоисключающе с <paramref name="Target" />.
/// </param>
public sealed record ModuleFieldSpec(
    string Key, string Title, string Type,
    IReadOnlyList<string>? Tags = null, bool Required = false, bool Locked = true,
    string? Target = null, string? TargetRole = null, Guid? EnumTargetId = null, bool ReferenceOnly = false)
{
    public IReadOnlyList<string> Tags { get; init; } = Tags ?? [];
}

/// <summary>
/// Объявление типа модуля в словах ядра. Переводит объявление слой Api — он один знает и модули, и ядро.
/// </summary>
/// <param name="Parent">
/// КОД родительского типа — или <c>null</c>, если тип ничего не наследует (issue #962).
///
/// <para>По коду, а не по <c>Guid</c>: идентификатор в каждой установке свой, и в объявлении его
/// нет — та же причина, по которой в скелете запрещены виды полей, адресующие цель. Родителя
/// обязана разрешать ТЗ CORE-30: опора — ядро или свой владелец, иначе при выключенном модуле тип
/// остался бы без родителя, то есть неописуемым, хотя сам никуда не делся.</para>
///
/// <para>⚠️ Модулям это пока НЕ отдано: <c>ModuleRecordType</c> родителя не объявляет, потому что
/// сегодня наследник нужен одному ядру («Сотрудник» производен от «Персоны», ТЗ CORE-7/TYPE-7.1).
/// Понадобится модулю — вернётся туда тем же приёмом, по коду цели и с той же проверкой. Поле с
/// выбором, у которого нет ни одного пользователя, — обещание, которое некому исполнить.</para>
/// </param>
/// <param name="SkipWhenBlocked">
/// Что делать, если тип ЗАВЕСТИ НЕЛЬЗЯ, а его ещё нет: <c>false</c> (умолчание) — отказ старта,
/// <c>true</c> — тип не заводится, и об этом пишется в журнал запуска.
///
/// <para>Завести нельзя по трём причинам: код занят чужим типом, занято имя или нет того, на
/// что объявление опирается — родителя либо типа-цели поля.</para>
///
/// <para>Нужно ядру и только ему, и разница с модулем существенна. Модуль включает
/// администратор — отказ старта для него действие: выключить модуль и разобраться. Ядро выключить
/// нельзя, поэтому его отказ — это неподнимаемая установка, а совет «переименуйте тип» требует
/// работающего приложения (ревью PR #1052). Пропуск же не портит ничего: справочник просто не
/// появляется, пока условия не сложатся.</para>
///
/// <para>Справочник сотрудников производен от «Персоны», а «Персону» ядро НЕ заводит: она
/// существует у заказчика потому, что её когда-то завёл человек. На чистой установке справочников
/// нет ни одного — и отказ старта означал бы, что новая установка не поднимается вовсе (поймано
/// тестом; живая проверка на копии рабочей базы этого показать не может в принципе — там
/// «Персона» есть).</para>
///
/// <para>⚠️ Послабление касается ТОЛЬКО случая «ни родителя, ни наследника». Если тип уже заведён,
/// а родитель пропал — это отказ при любом значении: существующий «Сотрудник» остался бы без ФИО,
/// и заметили бы это не здесь.</para>
/// </param>
public sealed record ModuleTypeSpec(
    string Module, string Code, string Name, SchemaEditLevel Level,
    IReadOnlyList<ModuleFieldSpec> Fields, string? Group = null, DocumentTypeKind Kind = DocumentTypeKind.Document,
    string? Parent = null, bool SkipWhenBlocked = false,
    TypeStorage Storage = TypeStorage.SharedObject, Guid? CanonicalId = null, IReadOnlyList<string>? TypeTags = null);

/// <summary>
/// Проекция объявленного модулем типа в схему (ТЗ CORE-20.1, CORE-20.2, issue #958).
///
/// <para><b>Зачем проекция, а не ветка в расчёте эффективных полей.</b> Схему типа читают НАПРЯМУЮ
/// девять мест на сервере, мимо <see cref="DocumentTypeSchemaReader"/>, — и среди них реестр тэгов
/// (<see cref="SchemaTags"/>), на котором стоят печать, метаданные генерации и ключ идентичности
/// материала. Подмешивай мы системные поля веткой резолвера, тэг на системном поле не нашёлся бы, и
/// «печать теряет поле» случилось бы не в тесте, а у заказчика. Положив их в схему обычными полями
/// с метками <c>origin</c> и <c>locked</c>, мы получаем тэги, печать, ссылки, охрану записи и аудит
/// без единой правки в них.</para>
///
/// <para><b>Идемпотентность.</b> Вызывается при КАЖДОМ старте. Повторный запуск не плодит полей и
/// не затирает работу администратора: его поля остаются как есть, а объявленное кладётся ПОВЕРХ
/// того, что лежит, — не пересобирая поле поимённо. Подпись системного поля, правленная
/// администратором, переживает проекцию (иначе его правка молча отменялась бы первым же
/// перезапуском), а подпись, которой он не касался, обновляется новой версией модуля.</para>
///
/// <para><b>Почему это не обход F2.</b> <see cref="SchemaEditPolicy"/> стережёт редактор
/// АДМИНИСТРАТОРА. Здесь пишет модуль — второй законный автор схемы, и ему политика администратора
/// не указ (иначе он не смог бы убрать собственное поле: политика запрещает исчезновение поля
/// модуля). ⚠️ Поэтому у этой команды не должно появиться ни одного адреса: попав в HTTP, она
/// становится дырой в F2 целиком. Стережёт <c>ModuleTypeProjectionTests</c>.</para>
///
/// <para><b>Отказ старта.</b> Расхождение объявления с тем, что лежит в базе, останавливает
/// приложение и называет, что именно не сошлось (решение владельца 22.09.2026, тот же приём, что у
/// прав модуля и у миграции справочников). Тихая версия этого отказа — печать, печатающая
/// пустоту, и искать её будут долго.</para>
/// </summary>
public sealed record ProjectModuleTypeCommand(ModuleTypeSpec Spec) : IRequest<DocumentType?>;

public sealed class ModuleTypeProjectionHandler(IRepository<DocumentType> repo, TagCatalog tags,
    IRepository<PrimitiveType> primitiveTypes, IRepository<EnumType> enumTypes)
    : IRequestHandler<ProjectModuleTypeCommand, DocumentType?>
{
    /// <summary>
    /// Виды значения, которым не нужна ссылка на другой тип, — единственные, что модуль вправе
    /// объявить. Белый список, а не чёрный: новый вид поля появится однажды в другом файле, и
    /// «чего нет в списке — отказ» встретит его вопросом, а список запретов — молчанием.
    /// </summary>
    private static readonly HashSet<string> SelfContainedKinds = new(StringComparer.Ordinal)
        { "string", "text", "number", "date", "boolean", "image", "file" };

    /// <summary>
    /// Виды значения, которые цель ПРИНИМАЮТ — по коду типа (<see cref="ModuleFieldSpec.Target" />).
    /// Список отдельный и короткий нарочно: каждый вид тут требует своей проверки цели (род, чей
    /// он, тот ли справочник), и вид без потребителя означал бы непроверенную проверку.
    /// </summary>
    private static readonly HashSet<string> TargetedKinds = new(StringComparer.Ordinal) { "complex", "primitive", "enum" };

    public async ValueTask<DocumentType?> Handle(ProjectModuleTypeCommand cmd, CancellationToken ct)
    {
        var spec = cmd.Spec;
        Validate(spec, tags);

        var all = await repo.GetAllAsync(ct);
        // Код ищем БЕЗ учёта регистра — именно так его стережёт от повторов редактор типов
        // (EnsureUnique). Сверяй мы посимвольно, «work» в базе и «WORK» в объявлении разошлись бы:
        // проекция завела бы второй тип, а администратор после этого не сохранил бы ни одного из
        // двух — уникальность кода запрещала бы оба.
        var type = all.FirstOrDefault(t => string.Equals(t.Code, spec.Code, StringComparison.OrdinalIgnoreCase));
        // Код занят ЧУЖИМ типом. Для модуля это отказ старта: администратор выключит модуль и
        // разнимет совпадение. Для ядра — ПРОПУСК (нашло ревью PR #1055): ядро не выключить, а
        // совет «переименуйте код» требует работающего приложения — то есть на базе, где тип с
        // таким кодом когда-то завёл человек, приложение не поднялось бы НИКОГДА. Нашего
        // справочника при этом не существует, заводить нечего, и пропуск ничего не портит.
        if (ForeignCodeHolder(spec, all) is { } foreign)
        {
            if (spec.SkipWhenBlocked) return null;
            throw ForeignCodeRefusal(foreign, spec);
        }

        if (spec.CanonicalId is { } id && (type is not null && type.Id != id
            || all.Any(existing => existing.Id == id && existing != type)))
            throw new ConflictException($"Код или идентификатор системного типа «{spec.Code}» занят чужим определением.");

        if (type is not null && IncompatibleOpenDefinition(spec, type)) return null;

        var parentId = ResolveParent(spec, all, typeExists: type is not null);
        // Родителя нет, наследника тоже — заводить нечего (см. SkipWhenBlocked).
        if (parentId is null && spec.Parent is { Length: > 0 } && type is null) return null;

        // Цели полей — тем же порядком и с тем же послаблением: нет типа единицы измерения, нет и
        // классификатора, который её требует.
        if (await ResolveTargetsAsync(spec, all, ct) is not { } targets) return null;

        if (type is null)
        {
            if (NameTakenBy(spec, all) is { } taken)
            {
                if (spec.SkipWhenBlocked) return null;
                throw NameTakenRefusal(spec, taken);
            }

            var schema = JsonDocument.Parse(Schema(spec, existing: null, targets).ToJsonString());
            type = spec.CanonicalId is { } canonicalId
                ? DocumentType.Restore(canonicalId, spec.Name, spec.Code, spec.Kind, parentId, schema,
                    JsonDocument.Parse("[]"), false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    module: spec.Module, storage: spec.Storage, editLevel: spec.Level)
                : DocumentType.Create(spec.Name, spec.Code, spec.Kind, parentId, schema,
                    spec.Module, TypeVisibility.Shared, storage: spec.Storage, editLevel: spec.Level);
            type.SetGroup(spec.Group);
            EnsureCardinalityHolds(tags, type, all, spec);
            await repo.AddAsync(type, ct);
            await repo.SaveChangesAsync(ct);
            return type;
        }

        var projected = JsonDocument.Parse(Schema(spec, type.Schema, targets).ToJsonString());
        // Родителя трогаем ТОЛЬКО если объявление о нём говорит (ревью PR #1052). Иначе каждый
        // старт обнулял бы родителя у всех типов модулей: объявление модуля родителя не несёт, а
        // администратор его ставит — это штатное действие (тип модуля вправе опереться на тип ядра,
        // ТЗ CORE-30). Тип молча терял бы унаследованные поля, и виновником выглядел бы кто угодно,
        // кроме перезапуска.
        //
        // Ставим ДО проверки кратности: она считает по цепочке наследования, и посчитанная по
        // прежней цепочке сказала бы про набор полей, которого уже не будет.
        if (spec.Parent is { Length: > 0 }) type.SetParent(parentId);
        EnsureCarrierUnchanged(type, spec);
        EnsureKindUnchanged(type, spec);
        EnsureCardinalityHolds(tags, type.WithSchema(projected), all, spec);
        type.UpdateSchema(projected);
        // Уровень и владелец — свойства модуля, и он их подтверждает каждым стартом.
        // Название и группу НЕ трогаем после создания: их правит администратор, и возвращать их
        // объявлением значило бы отменять его работу молча.
        type.SetLevel(spec.Level);
        type.SetOwner(spec.Module);
        repo.Update(type);
        await repo.SaveChangesAsync(ct);
        return type;
    }

    /// <summary>
    /// Пробная проекция справочников и сведений строки в порядке запуска 3.6.16.
    /// Прежний выпуск пропускал только отсутствующую цель и доходил до проверок
    /// схемы даже у несовместимого открытого типа. База и входные определения не меняются.
    /// </summary>
    public static IReadOnlyList<(string Code, string Reason)> PreviousCatalogConflicts(
        IReadOnlyList<ModuleTypeSpec> specs, IReadOnlyList<DocumentType> all, TagCatalog tags,
        IReadOnlyList<DocumentType> beforeUpdate)
    {
        var catalog = all.ToList();
        var originals = beforeUpdate.ToDictionary(type => type.Id);
        var conflicts = new List<(string, string)>();
        foreach (var spec in specs)
        {
            try
            {
                if (ProjectPreviousCatalog(spec, catalog, tags) is not { } projected) continue;
                // Старый выпуск удаляет системные поля, которых нет в его объявлении. Сохраняем
                // ключи, существовавшие до обновления, в том числе принятые под именем заказчика.
                if (originals.GetValueOrDefault(projected.Id) is { } original)
                {
                    var projectedKeys = DocumentTypeSchemaReader.OwnFields(projected.Schema).Select(field => field.Key).ToHashSet();
                    var removed = DocumentTypeSchemaReader.OwnFields(original.Schema).Select(field => field.Key)
                        .Where(key => !projectedKeys.Contains(key)).ToArray();
                    if (removed.Length > 0)
                        conflicts.Add((spec.Code, $"Прежний проектор удалит существующие поля: {string.Join(", ", removed)}."));
                }
                catalog.RemoveAll(type => type.Id == projected.Id);
                catalog.Add(projected);
                if (spec.Code == CoreRecordTypes.WorkTypeCode
                    && PreviousWorkLookupConflict(beforeUpdate, catalog) is { } reason)
                    conflicts.Add((spec.Code, reason));
            }
            catch (ConflictException error)
            {
                conflicts.Add((spec.Code, error.Message));
                break;
            }
        }
        return conflicts;
    }

    private static string? PreviousWorkLookupConflict(IReadOnlyList<DocumentType> beforeUpdate,
        IReadOnlyList<DocumentType> projected)
    {
        if (CoreDirectories.Family(beforeUpdate, CoreRecordTypes.WorkTypeCode) is not { } workTypes) return null;
        var projectedById = projected.ToDictionary(type => type.Id);
        foreach (var original in workTypes.Values)
        {
            // 3.6.16 читает первые два identity. Добавленные при откате канонические поля
            // могут вытеснить пользовательские из поиска, даже когда они остаются в схеме.
            var keys = SchemaTags.OrderedKeysWithTag(original, beforeUpdate, FunctionalTag.Identity).Take(2).ToArray();
            var previousKeys = SchemaTags.OrderedKeysWithTag(projectedById[original.Id], projected,
                FunctionalTag.Identity).Take(keys.Length);
            if (!keys.SequenceEqual(previousKeys))
                return $"Прежний проектор изменит действующий ключ поиска у типа «{original.Name}»: {string.Join(", ", keys)}.";
        }
        return null;
    }

    private static DocumentType? ProjectPreviousCatalog(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all,
        TagCatalog tags)
    {
        var type = all.FirstOrDefault(type => string.Equals(type.Code, spec.Code, StringComparison.OrdinalIgnoreCase));
        if (ForeignCodeHolder(spec, all) is not null) return null;

        var targets = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var field in spec.Fields.Where(field => field.Target is not null))
        {
            if (TargetOf(field, all) is not { } target) return null;
            if (!CanUseTarget(spec, target))
                throw new ConflictException($"Тип «{target.Name}» несовместим с целью поля «{field.Key}».");
            targets[field.Key] = target.Id;
        }

        if (type is null && NameTakenBy(spec, all) is not null) return null;
        var schema = JsonDocument.Parse(Schema(spec, type?.Schema, targets).ToJsonString());
        if (type is not null)
        {
            EnsureCarrierUnchanged(type, spec);
            EnsureKindUnchanged(type, spec);
        }
        var projected = type?.WithSchema(schema) ?? DocumentType.Create(spec.Name, spec.Code, spec.Kind,
            null, schema, spec.Module, TypeVisibility.Shared, storage: spec.Storage, editLevel: spec.Level);
        EnsureCardinalityHolds(tags, projected, all, spec);
        return projected;
    }

    /// <summary>
    /// Носитель данных у заведённого типа не меняется проекцией (ТЗ CORE-16, issue #1076).
    ///
    /// <para>Объявить носитель модуль вправе — но объявление подтверждается каждым запуском, а
    /// перенос данных запуском не делается. Пропусти мы смену молча, записи прежнего носителя
    /// остались бы лежать там, где их больше никто не читает: объекты общей таблицы — вне модуля,
    /// строки таблицы модуля — вне общих списков. Ни одного отказа при этом не случилось бы, и
    /// «данные пропали» пришло бы от заказчика.</para>
    ///
    /// <para>Отказ останавливает старт, как и прочие расхождения объявления с базой. Выход — своя
    /// миграция модуля, которая данные переносит, и уже после неё объявление, которое совпадает.</para>
    /// </summary>
    private static void EnsureCarrierUnchanged(DocumentType type, ModuleTypeSpec spec)
    {
        if (type.Storage == spec.Storage) return;
        throw new ConflictException(
            $"{Who(spec)} объявляет для типа «{spec.Code}» носитель данных «{spec.Storage}», а " +
            $"заведён он с носителем «{type.Storage}». Проекция носитель не меняет: перенос записей " +
            "из одного носителя в другой — миграция модуля, а не свойство, которое подтверждают " +
            "запуском. Перенесите данные своей миграцией, и тогда объявление сойдётся; до тех пор " +
            "записи прежнего носителя читать было бы некому.");
    }

    /// <summary>
    /// Род у заведённого типа не меняется проекцией (change <c>plan-06-estimate-model</c>) — по той же
    /// причине, что носитель. Род решает, где тип живёт: составной — в справочниках и полях, документ — в
    /// комплектах и печати. Пропусти мы смену молча, тип остался бы в прежнем месте, а объявление
    /// говорило бы другое, и ни один журнал не объяснил бы, почему.
    /// </summary>
    private static void EnsureKindUnchanged(DocumentType type, ModuleTypeSpec spec)
    {
        if (type.Kind == spec.Kind) return;
        throw new ConflictException(
            $"{Who(spec)} объявляет тип «{spec.Code}» родом «{spec.Kind}», а заведён он родом «{type.Kind}». " +
            "Проекция род не меняет: объекты прежнего рода живут в своих местах (справочник или комплект), и " +
            "перенос их — миграция модуля, а не свойство, которое подтверждают запуском.");
    }

    /// <summary>
    /// Кратность тэгов после проекции (ТЗ TYPE-21, issue #959; ревью PR #1012).
    ///
    /// <para>Объявление модуля ставит тэги на свои поля, а рядом в том же типе (и в его потомках)
    /// уже могут стоять поля заказчика с теми же тэгами. Пропусти мы это — модуль завёл бы тип,
    /// который администратор не сможет сохранить НИКОГДА, а на уровнях «закрытый» и «расширяемый»
    /// не сможет и починить: снимать тэг с поля модуля ему не дадут.</para>
    ///
    /// <para>Отказ останавливает старт, как и прочие расхождения объявления с базой: тихо это
    /// значило бы оставить систему с типом, в котором код модуля найдёт не то поле.</para>
    /// </summary>
    private static void EnsureCardinalityHolds(TagCatalog tags, DocumentType projected, IReadOnlyList<DocumentType> all,
        ModuleTypeSpec spec)
    {
        var violations = TagCardinalityValidator.Validate(tags, projected, all);
        if (violations.Count == 0) return;
        throw new ConflictException(
            $"Объявление, которое делает {Who(spec)}, нарушает кратность тэгов в типе «{spec.Code}»: " +
            string.Join(" ", violations.Select(v => v.Describe())) +
            " Снимите тэг с поля заказчика или уберите его из объявления модуля: " +
            "иначе тип нельзя будет сохранить из редактора.");
    }

    /// <summary>
    /// Новая схема: системные поля по объявлению — первыми, поля заказчика — следом, как лежали.
    /// Остальное в схеме (группы, исключения, переопределения, тэги типа, справка) не трогаем: это
    /// работа администратора, и проекция о ней ничего не знает.
    /// </summary>
    private static JsonObject Schema(
        ModuleTypeSpec spec, JsonDocument? existing, IReadOnlyDictionary<string, Guid> targets)
    {
        var root = existing is null
            ? new JsonObject()
            : JsonNode.Parse(existing.RootElement.GetRawText()) as JsonObject ?? new JsonObject();

        var wasFields = root["fields"] as JsonArray ?? [];
        var customer = new List<JsonNode?>();
        var system = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var f in wasFields)
        {
            if (f is not JsonObject obj) continue;
            var key = obj["key"]?.GetValue<string>() ?? "";
            var fromModule = obj[SchemaFieldOrigin.Property]?.GetValue<string>() == SchemaFieldOrigin.Module;
            if (!fromModule)
            {
                // Поле заказчика с тем же ключом, что у системного, — то самое расхождение, ради
                // которого старт и останавливается: обе записи попали бы в схему, и кто из них
                // достанется коду модуля, решал бы порядок.
                if (spec.Fields.Any(sf => string.Equals(sf.Key, key, StringComparison.Ordinal)))
                    throw new ConflictException(
                        $"В типе «{spec.Code}» уже есть поле заказчика «{key}», а {Who(spec)} " +
                        "объявляет системное поле с тем же ключом. Переименуйте поле " +
                        "заказчика — иначе непонятно, из какого из двух код модуля читает значение.");
                customer.Add(obj.DeepClone());
                continue;
            }
            system[key] = (JsonObject)obj.DeepClone()!;
        }

        var fields = new JsonArray();
        foreach (var f in spec.Fields) fields.Add(Field(f, system.GetValueOrDefault(f.Key), targets));
        foreach (var c in customer) fields.Add(c);

        root["fields"] = fields;
        if (spec.TypeTags is { } tags) root["tags"] = new JsonArray([.. tags.Select(tag => (JsonNode?)tag)]);
        return root;
    }

    /// <summary>Неизменённое заводское определение, которое проекция может воссоздать.</summary>
    public static bool IsInitialType(DocumentType type, ModuleTypeSpec spec, IReadOnlyList<DocumentType> all)
    {
        if (type.Code != spec.Code || type.Name != spec.Name || type.Kind != spec.Kind
            || type.Module != spec.Module || type.Storage != spec.Storage || type.EditLevel != spec.Level
            || spec.CanonicalId is not null || type.Visibility != TypeVisibility.Shared || type.ReadChannels.Count != 0
            || spec.Parent is not null || type.ParentId is not null || type.Group != spec.Group
            || type.IsAbstract || type.AllowsProxy || type.PluginBindings.RootElement.ValueKind != JsonValueKind.Array
            || type.PluginBindings.RootElement.GetArrayLength() != 0)
            return false;
        var targets = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var field in spec.Fields.Where(field => field.Target is not null || field.TargetRole is not null))
        {
            if (TargetOf(field, all) is not { } target) return false;
            targets[field.Key] = target.Id;
        }
        return JsonNode.DeepEquals(JsonNode.Parse(type.Schema.RootElement.GetRawText()), Schema(spec, null, targets));
    }

    public static JsonDocument ClassificationSchema() => JsonDocument.Parse(Schema(
        CoreRecordTypes.ClassificationGroup, null, new Dictionary<string, Guid>
        {
            [ClassificationTrees.TreeKey] = ClassificationTrees.EnumId,
            [ClassificationTrees.ParentKey] = ClassificationTrees.GroupTypeId,
        }).ToJsonString());

    /// <summary>
    /// Поле модуля = то, что лежит, ПОВЕРХ которого положено объявленное.
    ///
    /// <para>⚠️ Не пересборка поимённо, и это главное здесь. Пересборка сохраняет ровно те свойства,
    /// которые я перечислил, и молча стирает все остальные — а политика правки разрешает
    /// администратору кое-что добавлять и на поле модуля: на уровне «расширяемый» он ВПРАВЕ дописать
    /// варианты перечисления (убирать нельзя — прежние записи на них ссылаются). Стирались бы они
    /// каждым стартом, мимо политики и без единого отказа, а записи ссылались бы в пустоту. Тот же
    /// класс ошибки стоил дефекта в #1004 и ещё одного в #1008; лечится он не памятью, а тем, что
    /// умолчание здесь — «сохранить», а не «забыть».</para>
    /// </summary>
    internal static JsonObject Field(
        ModuleFieldSpec f, JsonObject? existing, IReadOnlyDictionary<string, Guid> targets)
    {
        var node = existing ?? [];

        node["key"] = f.Key;
        node["type"] = f.Type;

        // Цель ведёт модуль, как обязательность и тэги: перестал объявлять — ссылки быть не должно.
        // ⚠️ Идентификатор кладётся СТРОКОЙ: так его пишет редактор типов и так читает
        // SchemaFieldInfo. Положи мы его иначе — поле нарисовалось бы, а цель не нашлась.
        if (targets.TryGetValue(f.Key, out var target)) node["typeId"] = target.ToString();
        else node.Remove("typeId");

        node[SchemaFieldOrigin.Property] = SchemaFieldOrigin.Module;
        node[SchemaFieldLock.Property] = f.Locked;
        if (f.ReferenceOnly) node["referenceOnly"] = true;
        node["title"] = MergedTitle(f, node);
        node[SchemaFieldModuleTitle.Property] = f.Title;

        // Обязательность и тэги ведёт модуль: чего он больше не объявляет, того быть не должно —
        // иначе снятый тэг оставался бы в базе и код продолжал бы находить по нему поле.
        if (f.Required) node["required"] = true; else node.Remove("required");
        if (f.Tags.Count > 0) node["tags"] = new JsonArray([.. f.Tags.Select(t => (JsonNode?)t)]);
        else node.Remove("tags");

        return node;
    }

    /// <summary>
    /// Чья подпись победит. Правка администратора остаётся; нетронутая подпись обновляется
    /// объявлением. Различает их <see cref="SchemaFieldModuleTitle"/> — подпись, какой её положила
    /// прошлая проекция.
    /// </summary>
    private static string MergedTitle(ModuleFieldSpec f, JsonObject node)
    {
        if (node["title"] is not JsonValue title || !title.TryGetValue<string>(out var shown)
            || string.IsNullOrEmpty(shown)) return f.Title;

        // Метки нет — поле легло до того, как она появилась. Отличить правку человека от прошлого
        // объявления уже нечем, и выбор здесь в пользу человека: его работа дороже одной подписи.
        // Метку ставим сейчас, и со следующего старта поле живёт по общему правилу.
        if (node[SchemaFieldModuleTitle.Property] is not JsonValue moduleTitle
            || !moduleTitle.TryGetValue<string>(out var declared) || declared is null) return shown;

        return string.Equals(shown, declared, StringComparison.Ordinal) ? f.Title : shown;
    }

    /// <summary>
    /// Имя нового типа не должно быть занято (issue #962).
    ///
    /// <para>Дыра, найденная на живой базе: проекция создавала тип, минуя проверку уникальности
    /// имени, которая стоит на пути администратора (<c>EnsureUnique</c>). Последствие не в том, что
    /// имён станет два, — а в том, что ПОСЛЕ этого из редактора не сохранится НИ ОДИН из двух
    /// типов: уникальность запретит обоих. Приложение при этом поднимется, и связь между «не
    /// сохраняется тип» и «полгода назад появился модуль» никто не восстановит.</para>
    ///
    /// <para>Наступили на это с «Сотрудником»: в рабочей базе тип с кодом <c>Персона</c> носит имя
    /// «Сотрудник» (ТЗ TYPE-7.1 велит вернуть ему «Лицо» — ровно «чтобы два типа не назывались
    /// одинаково»). Проверка кода тут не спасает: коды как раз РАЗНЫЕ.</para>
    ///
    /// <para>Только при СОЗДАНИИ. У существующего типа имя ведёт администратор, и проекция его не
    /// трогает — сверять его с объявлением значило бы запрещать переименование задним числом.</para>
    /// </summary>
    public static DocumentType? NameTakenBy(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all) =>
        all.FirstOrDefault(
            t => string.Equals(t.Name.Trim(), spec.Name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static ConflictException NameTakenRefusal(ModuleTypeSpec spec, DocumentType taken) =>
        new($"{WhoCapitalized(spec)} заводит тип «{spec.Name}» (код «{spec.Code}»), а тип с таким " +
            $"именем уже есть — код «{taken.Code}», принадлежит {TypeOwnershipRules.OwnerWords(taken.Module)}. " +
            "Завести второй нельзя: после этого из редактора не сохранился бы ни один из двух — " +
            "уникальность имени запретила бы обоих. Переименуйте существующий тип.");

    /// <summary>
    /// Родитель по КОДУ из объявления (issue #962) — или <c>null</c>, если родителя не объявляли.
    ///
    /// <para>Отказ старта, а не тихий пропуск, обеим половинам. Нет типа с таким кодом — наследник
    /// поднялся бы без половины полей, и «Сотрудник» оказался бы без ФИО: форма нарисовалась бы,
    /// печать промолчала, а заметили бы это на выгрузке. Опора запрещена по ТЗ CORE-30 — тип ядра
    /// остался бы без родителя при выключенном модуле, то есть неописуемым, хотя сам никуда не
    /// делся; ровно это проверяет <c>EnsureParentAllowsDerived</c> на пути администратора, и
    /// проекция не вправе быть дырой мимо него.</para>
    /// </summary>
    private static Guid? ResolveParent(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all, bool typeExists)
    {
        if (string.IsNullOrWhiteSpace(spec.Parent)) return null;

        var parent = all.FirstOrDefault(
            t => string.Equals(t.Code, spec.Parent, StringComparison.OrdinalIgnoreCase));

        // Ни родителя, ни наследника — чистая установка: справочников в ней нет ни одного, и
        // выводить один из другого не из чего. Заведётся сам, как только появится родитель.
        if (parent is null && !typeExists && spec.SkipWhenBlocked) return null;

        if (parent is null)
            throw new ConflictException(
                $"{WhoCapitalized(spec)} объявляет тип «{spec.Code}» производным от «{spec.Parent}», а типа с " +
                "таким кодом в системе нет. Наследник поднялся бы без унаследованных полей — с виду " +
                "целый, но без половины сведений. Проверьте код родителя в объявлении: его могли " +
                "переименовать из редактора типов.");

        if (!TypeOwnershipRules.Allows(spec.Module, parent.Module))
            throw new ConflictException(
                $"{WhoCapitalized(spec)} объявляет тип «{spec.Code}» производным от «{parent.Name}», а тот " +
                $"принадлежит {TypeOwnershipRules.OwnerWords(parent.Module)} (ТЗ CORE-30). Опора " +
                "разрешена на ядро и на своего владельца: иначе при выключенном модуле наследник " +
                "остался бы без родителя — неописуемым, хотя сам никуда не делся.");

        if (parent.Kind != spec.Kind)
            throw new ConflictException(
                $"{WhoCapitalized(spec)} объявляет тип «{spec.Code}» ({spec.Kind}) производным от «{parent.Name}» " +
                $"({parent.Kind}). Наследование идёт внутри одного рода: род решает, чем объект " +
                "является, и сменить его через родителя значило бы описать одну сущность дважды.");

        return parent.Id;
    }

    /// <summary>
    /// Цели полей по КОДАМ из объявления (issue #963): «ключ поля → идентификатор типа-цели».
    /// <c>null</c> — тип заводить нельзя: цели нет, а послабление разрешено (см. SkipWhenBlocked).
    ///
    /// <para>Отказы — те же, что у родителя, и по тем же причинам. Цель принадлежит чужому модулю:
    /// при его выключении ссылка повисла бы, и сильнее всего это бьёт по ядру — оно выключению не
    /// подлежит, а половина его справочника уехала бы вместе с модулем (ТЗ CORE-30). Не тот род:
    /// составное поле умеет показывать только составной тип, документ в нём не нарисуется.</para>
    ///
    /// <para>⚠️ А вот «типа-цели в системе нет» — это ПРОПУСК при <c>SkipWhenBlocked</c>, и для уже
    /// заведённого типа тоже. Так было не всегда: сначала (issue #963) пропуск касался только
    /// чистой установки, а пропавшая цель у существующего типа останавливала старт. Аргумент был
    /// «поле без цели не должно существовать молча», и он неверен дважды. Во-первых, отказ старта
    /// этого поля не исправляет: оно уже такое, каким лежит в базе. Во-вторых, выбраться из отказа
    /// нечем — «заведите тип единиц заново» делается в приложении, которое не поднимается; ровно
    /// этот замкнутый круг ревью PR #1055 нашло у совпадения кодов, а здесь он воспроизвёлся сам,
    /// на тестовой базе, где тип единиц был стёрт: упал не один тест, а весь прогон, и по виду —
    /// «сломалось всё». Сценарий у заказчика тот же: администратор сводит два справочника единиц в
    /// один и удаляет прежний тип. Теперь справочник остаётся как есть, а причина уходит в журнал
    /// запуска предупреждением — приложение живо, и цель можно вернуть.</para>
    /// </summary>
    private async Task<Dictionary<string, Guid>?> ResolveTargetsAsync(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all, CancellationToken ct)
    {
        var resolved = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var f in spec.Fields)
        {
            if (f.Type is "primitive" or "enum")
            {
                var fieldType = await ResolveFieldTypeAsync(f, ct);
                resolved[f.Key] = FieldTypeDependencies.RequireAllowed(spec.Module, f.Key, fieldType).Id;
                continue;
            }
            if (spec.CanonicalId is { } ownId && f.ReferenceOnly && f.Target == spec.Code)
            {
                resolved[f.Key] = ownId;
                continue;
            }
            if (f.Target is not { Length: > 0 } && f.TargetRole is not { Length: > 0 }) continue;

            var target = TargetOf(f, all);

            // Зависимость может быть занята старым пользовательским определением. Для
            // отложенной проекции непригодная цель равнозначна отсутствующей.
            if (spec.SkipWhenBlocked && (target is null || !CanUseTarget(spec, target))) return null;

            if (target is null)
                throw new ConflictException(f.TargetRole is { Length: > 0 } role
                    ? $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» ссылку на " +
                      $"справочник с ролью «{role}», а роль не обеспечена: её не несёт ни один тип, несут " +
                      "несколько либо несёт тип, который справочником быть не может. Поле осталось бы без " +
                      "цели: не нарисовалось бы и не заполнилось. Назначьте роль одному составному типу в " +
                      "редакторе типов."
                    : $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» ссылку на тип " +
                      $"«{f.Target}», а типа с таким кодом в системе нет. Поле осталось бы без цели: не " +
                      "нарисовалось бы и не заполнилось, а справочник с виду был бы целым. Проверьте " +
                      "код цели в объявлении — его могли переименовать из редактора типов.");

            if (!TypeOwnershipRules.Allows(spec.Module, target.Module))
                throw new ConflictException(
                    $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» ссылку на " +
                    $"«{target.Name}», а тот принадлежит {TypeOwnershipRules.OwnerWords(target.Module)} " +
                    "(ТЗ CORE-30). Ссылаться разрешено на ядро и на своего владельца: иначе при " +
                    "выключенном модуле поле указывало бы в пустоту.");

            if (target.Kind != DocumentTypeKind.Composite)
                throw new ConflictException(
                    $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» ссылку на " +
                    $"«{target.Name}», а это {target.Kind}, не составной тип. Составное поле умеет " +
                    "показывать только составной тип — документ в нём не нарисуется.");

            resolved[f.Key] = target.Id;
        }

        return resolved;
    }

    private async Task<IFieldType?> ResolveFieldTypeAsync(ModuleFieldSpec field, CancellationToken ct)
    {
        if (field.EnumTargetId is { } id) return await enumTypes.GetByIdAsync(id, ct);

        var code = field.Target!.ToLowerInvariant();
        if (field.Type == "enum")
            return (await enumTypes.FindAsync(type => type.Code.ToLower() == code, ct)).SingleOrDefault();
        return (await primitiveTypes.FindAsync(type => type.Code.ToLower() == code, ct)).SingleOrDefault();
    }

    /// <summary>
    /// Код цели, которой в системе нет, — для журнала запуска (см. <c>ModuleTypeProjector</c>).
    /// Спрашивается ЗАНОВО по базе: причину пропуска называют фактами, а не памятью о том, почему
    /// команда вернула «не завёл».
    /// </summary>
    /// <returns>Чего нет — словами в родительном падеже: «типа «ЕдиницаИзмерения»» либо
    /// «справочника с ролью «role.organization»…». Журнал подставляет их в готовую фразу.</returns>
    public static string? MissingTargetOf(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all) =>
        spec.Fields
            .Where(f => f.Type is not ("enum" or "primitive"))
            .Where(f => f.Target is { Length: > 0 } || f.TargetRole is { Length: > 0 })
            .Where(f => TargetOf(f, all) is null)
            .Select(f => f.TargetRole is { Length: > 0 } role
                ? $"справочника с ролью «{role}» (роль не назначена ни одному типу, назначена нескольким " +
                  "либо типу, который справочником быть не может)"
                : $"типа «{f.Target}»")
            .FirstOrDefault();

    /// <summary>Занятая цель отложенной проекции, которую объявление не может использовать.</summary>
    public static string? IncompatibleTargetOf(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all) =>
        spec.Fields.Where(f => f.Type is not ("enum" or "primitive"))
            .Where(f => f.Target is { Length: > 0 } || f.TargetRole is { Length: > 0 })
            .Select(f => TargetOf(f, all))
            .FirstOrDefault(target => target is not null && !CanUseTarget(spec, target))?.Name;

    private static bool CanUseTarget(ModuleTypeSpec spec, DocumentType target) =>
        target.Kind == DocumentTypeKind.Composite && TypeOwnershipRules.Allows(spec.Module, target.Module);

    /// <summary>
    /// Цель поля: по коду типа либо по роли (issue #1101). Роль разрешает тот же расчёт, которым
    /// справочник находит порт модулей, — иначе поле счёта и список организаций в его форме могли бы
    /// смотреть на разные типы.
    /// </summary>
    private static DocumentType? TargetOf(ModuleFieldSpec f, IReadOnlyList<DocumentType> all) =>
        f.TargetRole is { Length: > 0 } role
            ? RoleResolution.Role(role, all).Root
            : all.FirstOrDefault(t => string.Equals(t.Code, f.Target, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Кто объявил — словами. У ядра модуля нет, и «модуль «core»» было бы неправдой: с issue #962
    /// по этому же пути ходит ядро, а отказ, называющий его модулем, отправил бы читателя искать
    /// выключатель, которого не существует. Тот же приём, что у
    /// <see cref="TypeOwnershipRules.OwnerWords" />.
    ///
    /// <para>⚠️ Глаголы в этих отказах — в НАСТОЯЩЕМ времени: «ядро объявляет» и «модуль объявляет»
    /// согласуются одинаково, а «объявил/объявило» разошлись бы по роду, и одна из двух половин
    /// звучала бы безграмотно.</para>
    /// </summary>
    private static string Who(ModuleTypeSpec spec) => TypeOwner.IsCore(spec.Module)
        ? "ядро"
        : $"модуль «{spec.Module}»";

    /// <summary>То же с заглавной — для начала фразы.</summary>
    private static string WhoCapitalized(ModuleTypeSpec spec) =>
        char.ToUpperInvariant(Who(spec)[0]) + Who(spec)[1..];

    /// <summary>
    /// Тип с этим кодом уже есть — но он должен принадлежать ТОМУ ЖЕ модулю.
    ///
    /// <para>Без этой проверки совпадение кода означало бы тихий захват: тип администратора (или
    /// чужого модуля) получал бы владельца и уровень правки от нас, мимо <c>TypeOwnershipRules</c>,
    /// которые стоят на всех остальных путях записи. Дальше — по цепочке: администратор теряет
    /// правку собственного типа, зависимый тип ядра нарушает ТЗ CORE-30 и перестаёт сохраняться, а
    /// при выключении модуля тип остаётся без родителя. Совпадение кода — случайность, и разнимать
    /// её должен человек, зная оба типа.</para>
    ///
    /// <para>⚠️ Для ядра последствие у отказа другое, и потому там пропуск (SkipWhenBlocked): ядро
    /// не выключить, а «переименуйте код» — совет, выполнимый только в работающем приложении.
    /// Отказом мы заперли бы установку навсегда, и заперли бы её заказчику, который всего лишь
    /// когда-то завёл тип с таким же кодом сам.</para>
    /// </summary>
    public static DocumentType? ForeignCodeHolder(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all) =>
        all.FirstOrDefault(t => string.Equals(t.Code, spec.Code, StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(t.Module, spec.Module, StringComparison.OrdinalIgnoreCase));

    public static bool IncompatibleOpenDefinition(ModuleTypeSpec spec, DocumentType type) =>
        spec.SkipWhenBlocked && type.EditLevel == SchemaEditLevel.Open
        && (type.Storage != spec.Storage || type.Kind != spec.Kind);

    private static ConflictException ForeignCodeRefusal(DocumentType type, ModuleTypeSpec spec) =>
        new(
            $"{WhoCapitalized(spec)} объявляет тип с кодом «{spec.Code}», а тип с таким кодом уже " +
            $"есть и принадлежит {TypeOwnershipRules.OwnerWords(type.Module)} — это «{type.Name}». " +
            "Проекция его не забирает: переименуйте код одного из двух. Иначе модуль стал бы вести " +
            "чужой тип, а его владелец молча потерял бы право его править.");

    /// <summary>
    /// Что проверяется ДО записи. Каждая строка — про то, что иначе сломается молча и поздно.
    /// </summary>
    private static void Validate(ModuleTypeSpec spec, TagCatalog tags)
    {
        foreach (var f in spec.Fields)
        {
            var targeted = f.Target is { Length: > 0 } || f.TargetRole is { Length: > 0 };
            if (f.EnumTargetId is not null)
            {
                if (f.Type != "enum" || targeted)
                    throw new ConflictException($"Поле «{f.Key}» должно ссылаться только на перечисление.");
                continue;
            }

            if (f.Target is { Length: > 0 } && f.TargetRole is { Length: > 0 })
                throw new ConflictException(
                    $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» цель дважды — " +
                    $"кодом «{f.Target}» и ролью «{f.TargetRole}». Цель у поля одна: какая из двух " +
                    "победит, решал бы порядок проверок.");

            if (f.TargetRole is { Length: > 0 } && f.Type is "enum" or "primitive")
                throw new ConflictException($"Тип поля «{f.Key}» задаётся кодом, роль справочника здесь неприменима.");

            if (f.TargetRole is { Length: > 0 } role && !tags.IsRole(role))
                throw new ConflictException(
                    $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» цель ролью " +
                    $"«{role}», а такой роли в реестре тэгов нет. Роль — тэг типа с признаком " +
                    "справочника; с опечаткой поле не нашло бы цель никогда.");

            if (targeted && !TargetedKinds.Contains(f.Type))
                throw new ConflictException(
                    $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» цель " +
                    $"«{f.Target ?? f.TargetRole}», а вид поля «{f.Type}» цели не принимает. Ссылка была бы записана " +
                    "в схему рядом с видом, который её не читает: поле нарисовалось бы пустым. " +
                    $"Цель принимают: {string.Join(", ", TargetedKinds.Order(StringComparer.Ordinal))}.");

            if (!targeted && !SelfContainedKinds.Contains(f.Type))
                throw new ConflictException(
                    $"{WhoCapitalized(spec)} объявляет полю «{f.Key}» типа «{spec.Code}» вид " +
                    $"«{f.Type}» без цели. Так нельзя: этот вид адресует цель — составной тип, " +
                    "перечисление, примитив или документ, — а без неё поле не нарисуется и не " +
                    "заполнится. Назовите код типа в «Target». " +
                    $"Хранят значение сами: {string.Join(", ", SelfContainedKinds.Order(StringComparer.Ordinal))}.");
        }

        var duplicates = spec.Fields.GroupBy(f => f.Key, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
            throw new ConflictException(
                $"{WhoCapitalized(spec)} объявляет тип «{spec.Code}» с повторяющимися полями: " +
                $"{string.Join(", ", duplicates)}. Второе объявление молча вытеснило бы первое.");

        foreach (var f in spec.Fields)
            foreach (var tag in f.Tags)
                if (tags.Find(Domain.Schema.TagCode.CodeOf(tag)) is null)
                    throw new ConflictException(
                        $"{WhoCapitalized(spec)} ставит полю «{f.Key}» типа «{spec.Code}» неизвестный " +
                        $"тэг «{tag}». Тэгом код находит поле — с опечаткой печать не нашла бы его никогда.");
    }
}
