using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Schema;

/// <summary>
/// Запись отвергнута охраной (issue #957). Род отказа — «данные запроса недопустимы» (400): ничего
/// не конфликтовало и никто не занят, прислали негодное значение.
/// </summary>
public class RecordWriteRefusedException(IReadOnlyList<AuditIssue> issues)
    : InvalidRequestException(Text(issues)), IDetailedRefusal
{
    public IReadOnlyList<RefusalDetail> Details { get; } =
        [.. issues.Select(i => new RefusalDetail(i.Code, i.Path, i.Message))];

    /// <summary>
    /// Текст называет ПОЛЯ, а не только факт отказа: «готово» задачи требует указать поле, и
    /// сообщение обязано выполнять это само — там, где адреса разобрать некому (журнал задачи,
    /// уведомление, чужой клиент), остаётся только оно.
    /// </summary>
    private static string Text(IReadOnlyList<AuditIssue> issues) =>
        "Запись не сохранена. " + string.Join(" ", issues.Select(i => i.Message));
}

/// <summary>
/// Охрана записи у адреса сохранения: прочитать справочники схемы и отказать, если охрана против.
///
/// ⚠️ Отдельной точкой, а не поведением конвейера Mediator: печатная форма пишет данные ПРЯМО в слое
/// API (<c>PrintFormEndpoints</c>), мимо Mediator, и «поведение на командах» выглядело бы тотальной
/// охраной, не будучи ею. Перечень охраняемых и намеренно не охраняемых путей — в доккомментарии
/// <see cref="RecordWriteGuard" />.
/// </summary>
public static class WriteGuard
{
    /// <summary>Пустой документ для создания: там «как лежит» — ничего.</summary>
    private static readonly JsonDocument Nothing = JsonDocument.Parse("{}");

    /// <summary>
    /// Два вопроса в одной точке: охрана схемы (issue #957) и правило архива (issue #1185). Второй
    /// стоит здесь, а не отдельным вызовом у адресов, потому что перечень путей записи уже один и
    /// уже стережётся — вторая перепись разошлась бы с первой при первом же новом адресе.
    /// Находки обоих собираются вместе: человеку незачем чинить запись в два захода.
    /// </summary>
    /// <param name="stored">Данные, как они лежат. Для создания — <c>null</c>.</param>
    /// <param name="alsoStanding">
    /// Ссылки, которые считаются стоявшими сверх лежащих в <paramref name="stored" />: вынос значения
    /// в общие данные создаёт запись, но ссылки в неё переезжают из сохранённого объекта-источника.
    /// На охрану схемы не влияет — только на правило архива.
    /// </param>
    public static async Task EnsureAllowedAsync(
        JsonDocument? stored, JsonDocument incoming, Guid typeId,
        IRepository<DocumentType> types, IRepository<PrimitiveType> primitives,
        IDomainObjectRepository objects, CancellationToken ct, IReadOnlySet<Guid>? alsoStanding = null)
    {
        // Справочник типов тяжёл и нужен обоим вопросам не всегда: читается по требованию и один раз.
        IReadOnlyDictionary<Guid, DocumentType>? loaded = null;
        async Task<IReadOnlyDictionary<Guid, DocumentType>> TypesById() =>
            loaded ??= (await types.FindAsync(_ => true, ct)).ToDictionary(t => t.Id);

        var was = (stored ?? Nothing).RootElement;
        List<AuditIssue> refusals =
        [
            .. await SchemaRefusalsAsync(was, incoming.RootElement, typeId, types, TypesById, primitives, ct),
            // ⚠️ Вне дешёвого выхода охраны схемы: открытых типов — все, а правило архива от уровня
            // правки типа не зависит.
            .. await ArchivedRefRule.RefusalsAsync(
                was, incoming.RootElement, typeId, alsoStanding, TypesById, objects, ct),
        ];
        if (refusals.Count > 0) throw new RecordWriteRefusedException(refusals);
    }

    /// <summary>
    /// Те же два вопроса для ПАКЕТА новых записей одного типа — находки каждой записи своим списком,
    /// в порядке пакета (change <c>plan-06-estimate-model</c>). Тип, уровень его схемы, справочник
    /// типов и примитивов читаются один раз на пакет, а не на запись: редакция сметы — тысячи строк, и
    /// вопрос на строку стоил бы тысяч обращений к базе. База трогается на запись только там, где в ней
    /// есть ссылки — правилу архива надо спросить, не в архиве ли они.
    /// </summary>
    public static async Task<IReadOnlyList<IReadOnlyList<AuditIssue>>> CreationRefusalsAsync(
        IReadOnlyList<JsonDocument> incoming, Guid typeId,
        IRepository<DocumentType> types, IRepository<PrimitiveType> primitives,
        IDomainObjectRepository objects, CancellationToken ct)
    {
        IReadOnlyDictionary<Guid, DocumentType>? loaded = null;
        async Task<IReadOnlyDictionary<Guid, DocumentType>> TypesById() =>
            loaded ??= (await types.GetAllAsync(ct)).ToDictionary(t => t.Id);

        // Тот же дешёвый выход, что у одиночной охраны: открытой схеме сверять нечего.
        var type = await types.GetByIdAsync(typeId, ct);
        var guarded = type is not null && !(type.EditLevel == SchemaEditLevel.Open && type.ParentId is null)
            && RecordWriteGuard.EffectiveLevel(typeId, await TypesById()) != SchemaEditLevel.Open;
        var primitivesById = guarded ? (await primitives.GetAllAsync(ct)).ToDictionary(p => p.Id) : null;

        var result = new List<IReadOnlyList<AuditIssue>>(incoming.Count);
        foreach (var doc in incoming)
        {
            List<AuditIssue> issues = guarded
                ? [.. RecordWriteGuard.Refusals(Nothing.RootElement, doc.RootElement, typeId, await TypesById(), primitivesById!)]
                : [];
            issues.AddRange(await ArchivedRefRule.RefusalsAsync(
                Nothing.RootElement, doc.RootElement, typeId, null, TypesById, objects, ct));
            result.Add(issues);
        }
        return result;
    }

    private static async Task<IReadOnlyList<AuditIssue>> SchemaRefusalsAsync(
        JsonElement was, JsonElement incoming, Guid typeId, IRepository<DocumentType> types,
        Func<Task<IReadOnlyDictionary<Guid, DocumentType>>> typesById,
        IRepository<PrimitiveType> primitives, CancellationToken ct)
    {
        // Дешёвый выход прежде тяжёлого чтения: у типа без родителя собственный уровень и есть
        // эффективный, а таких типов сегодня все 70 из 70. Полный справочник читается только там,
        // где охрана действительно работает.
        // В той же области могла остаться схема, прочитанная до блокировки записи.
        var type = (await types.FindAsync(candidate => candidate.Id == typeId, ct)).SingleOrDefault();
        if (type is null || (type.EditLevel == SchemaEditLevel.Open && type.ParentId is null)) return [];

        var byId = await typesById();
        if (RecordWriteGuard.EffectiveLevel(typeId, byId) == SchemaEditLevel.Open) return [];

        var primitivesById = (await primitives.GetAllAsync(ct)).ToDictionary(p => p.Id);
        return RecordWriteGuard.Refusals(was, incoming, typeId, byId, primitivesById);
    }
}
