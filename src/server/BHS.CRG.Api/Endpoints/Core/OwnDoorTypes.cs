using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;
using Mediator;

namespace BHS.CRG.Api.Endpoints.Core;

/// <summary>
/// Справочники ядра, записи которых пишутся СВОЕЙ дверью под своим правом, а общим адресом
/// справочников — нет (WORK-59). Реестр, а не условие в двери: вторая такая группа — сотрудники
/// (решение владельца по C15, work-01), третья — варианты работ (work-06): строка здесь, а не копия
/// отказа. Зеркало на клиенте — <c>OWN_DOORS</c> в
/// <c>shared/api/commonData.ts</c>.
///
/// <para>Дверь выбирает ближайший совместимый корень по цепочке предков, включая сам тип.
/// Вложенный справочник вместе со своими подтипами сохраняет собственную дверь.</para>
/// </summary>
public static class OwnDoorTypes
{
    /// <param name="Plural">Чьи записи — словами отказа: «Виды работ ведутся своим адресом…».</param>
    /// <param name="Right">Право — словами настройки ролей, как его видит администратор.</param>
    public sealed record OwnDoor(string TypeCode, string Door, string Permission, string Plural, string Right);

    public static readonly IReadOnlyList<OwnDoor> All =
    [
        new(CoreRecordTypes.WorkTypeCode, WorkTypeEndpoints.Door, CorePermissions.WorkTypesEdit,
            "Виды работ", "вести классификатор видов работ"),
        // Реквизиты сотрудника правит один экран — «Сотрудники» (решение владельца по C15, 11.11.2026).
        new(CoreRecordTypes.EmployeeCode, EmployeeEndpoints.Door, CorePermissions.EmployeesEdit,
            "Сотрудники", "заводить и править сотрудников"),
        // Варианты вида работ (WORK-49, work-06) — тем же правом, что и сам классификатор.
        new(CoreRecordTypes.WorkVariantCode, WorkVariantEndpoints.Door, CorePermissions.WorkTypesEdit,
            "Варианты вида работ", "вести классификатор видов работ"),
    ];

    internal sealed record Family(OwnDoor Door, Guid RootId, IReadOnlyDictionary<Guid, DocumentType> Types);

    internal sealed record Selection(IReadOnlyDictionary<Guid, Family> ByType, IReadOnlyDictionary<string, Family> ByCode);

    internal static Family? FindFamily(IReadOnlyList<DocumentType> types, string code) =>
        Select(types).ByCode.GetValueOrDefault(code);

    internal static IReadOnlyDictionary<Guid, DocumentType>? ReferenceFamily(Selection selection, string code)
    {
        var members = selection.ByType.Where(pair => pair.Value.Door.TypeCode == code)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Types[pair.Key]);
        return members.Count == 0 ? null : members;
    }

    internal static bool Contains(Selection selection, string code, Guid typeId) =>
        selection.ByType.GetValueOrDefault(typeId)?.Door.TypeCode == code;

    internal static Selection Select(IReadOnlyList<DocumentType> types)
    {
        var typesById = types.ToDictionary(type => type.Id);
        var roots = All.SelectMany(door => CoreDirectories.CompatibleRoots(types, door.TypeCode)
            .Select(type => (Type: type, Door: door))).ToDictionary(root => root.Type.Id, root => root.Door);
        var rootIds = roots.Keys.ToHashSet();
        var families = new Dictionary<Guid, Family>();
        var byType = new Dictionary<Guid, Family>();
        var byCode = new Dictionary<string, Family>(StringComparer.Ordinal);
        foreach (var group in types.Where(RoleResolution.IsDirectory)
            .GroupBy(type => CoreDirectories.NearestRoot(type, typesById, rootIds)))
        {
            if (group.Key is not { } root) continue;
            var family = new Family(roots[root], root, group.ToDictionary(type => type.Id));
            families.Add(root, family);
            foreach (var id in family.Types.Keys)
                byType.Add(id, family);
        }
        foreach (var door in All)
            if (CoreDirectories.ChooseRoot(families.Values.Where(family => family.Door == door),
                door.TypeCode, family => typesById[family.RootId].Code).Type is { } preferred)
                byCode.Add(door.TypeCode, preferred);
        return new Selection(byType, byCode);
    }

    /// <summary>
    /// Отказ общего адреса записи справочника со своей дверью — или <c>null</c>, если запись не из
    /// него. Общий адрес зовёт его на заведении (по типу), правке, удалении и отправке в архив (по
    /// записи).
    ///
    /// <para>Запись проверяется лёгким чтением — только среди типов закрытых семей и без данных:
    /// проверка стоит на КАЖДОЙ записи общих данных, и целиком читать каждую ради ответа «не вид
    /// работы» незачем. Справочника на экземпляре нет — запись не читается вовсе.</para>
    ///
    /// <para>Возврат из архива общим адресом НЕ отвергается: снять признак — всегда благо, и тем же
    /// правилом общий путь возвращает даже записи справочников модулей (<c>RecordArchiveHandlers</c>).
    /// Иначе окно выбора, вставка таблицы и «есть в архиве» при заведении, которые возвращают запись
    /// общим адресом, перестали бы возвращать вид работы. Вариант вида работ общий возврат проходит по
    /// правилам своей двери — архивный вид и живой тёзка дают отказ
    /// (<c>WorkVariantEndpoints.ReturnByCommonPathAsync</c>, ревью PR #1966). Принудительное удаление (<c>/purge</c>,
    /// CORE-34.2) тоже остаётся общим: это путь администратора, а не правка.</para>
    /// </summary>
    internal static async Task<IResult?> RefuseCommonPathAsync(
        Guid? recordId, Guid? typeId, IMediator m, IRepository<DocumentType> types, CancellationToken ct)
    {
        var families = Select(await types.GetAllAsync(ct)).ByType;
        if (typeId is null && recordId is { } id && families.Count > 0)
        {
            var matches = await m.Send(new CommonDataRefsByIdsQuery([.. families.Keys], [id]), ct);
            typeId = matches.SingleOrDefault()?.CompositeTypeId;
        }
        if (typeId is not { } type || !families.TryGetValue(type, out var family)) return null;

        var door = family.Door;
        return Results.Conflict(new
        {
            error = $"{door.Plural} ведутся своим адресом — {door.Door}, под правом «{door.Right}» " +
                    $"({door.Permission}). Общий адрес справочников их не заводит, не правит, не " +
                    "удаляет и не отправляет в архив.",
            door = door.Door,
        });
    }
}
