using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.Documents;

/// <summary>
/// Типы, скелет которых объявляет САМО ЯДРО (issue #962) — тем же механизмом, что и модули
/// (<see cref="ModuleTypeProjection" />, ТЗ CORE-20.1, CORE-20.2).
///
/// <para><b>Почему скелет от кода, а не «заведёт администратор».</b> ТЗ CORE-19 задаёт
/// «Сотруднику» уровень «расширяемый», а уровень, по CORE-19.1, определяется ПРОИСХОЖДЕНИЕМ поля:
/// запертые поля бывают только у полей модуля или ядра. Тип, заведённый человеком, открыт по
/// определению — и тогда ключ «ТабельныйНомер» переименуем, а вместе с ним ломается выгрузка в
/// бухгалтерию, ради которой справочник и отделён от учётных записей (CORE-7).</para>
///
/// <para><b>Отличие от <see cref="CoreOwnedTypes" />.</b> Тот — список кодов, которые ОДИН раз
/// перешла миграция: типы, заведённые людьми до появления владельца. Здесь — объявление, которое
/// подтверждается КАЖДЫМ стартом и правит схему. Списки не пересекаются по смыслу: «кому
/// принадлежит уже существующее» против «что ядро заводит само».</para>
///
/// <para>⚠️ Состав скелета наращивает заказчик (CORE-7.1), и ядро ему не мешает: уровень
/// «расширяемый» разрешает добавлять свои поля и править их. Заперто ровно то, что читает код.</para>
/// </summary>
public static class CoreRecordTypes
{
    /// <summary>Код справочника сотрудников. По нему ядро находит тип — см. <see cref="Employee" />.</summary>
    public const string EmployeeCode = "Сотрудник";

    /// <summary>Код типа-родителя: лицо любой организации (ТЗ TYPE-7.1).</summary>
    public const string PersonCode = "Персона";

    /// <summary>Код классификатора видов работ. По нему его найдут ссылки — см. <see cref="WorkType" />.</summary>
    public const string WorkTypeCode = "ВидРаботы";

    /// <summary>Код единого справочника единиц измерения.</summary>
    public const string UnitCode = "ЕдиницаИзмерения";

    public const string NomenclatureCode = "Номенклатура";
    public const string OnecKey = "КлючВ1С";

    private static readonly ModuleFieldSpec OnecReferenceKey = new(OnecKey, "Ключ в 1С", "string");

    public static ModuleTypeSpec Unit { get; } = new(
        TypeOwner.Core, UnitCode, "Единица измерения", SchemaEditLevel.Extendable,
        [
            new("Наименование", "Наименование", "string", [FunctionalTag.Identity], Locked: false),
            new("Код", "Код", "string", Locked: false),
            new("ПолноеНаименование", "Полное наименование", "string", Locked: false),
            new("МеждународноеОбозначение", "Международное обозначение", "string", Locked: false),
            OnecReferenceKey,
        ],
        Kind: DocumentTypeKind.Composite, SkipWhenBlocked: true);

    public static ModuleTypeSpec Nomenclature { get; } = new(
        TypeOwner.Core, NomenclatureCode, "Номенклатура", SchemaEditLevel.Extendable,
        [
            new("Наименование", "Наименование", "string", [FunctionalTag.Identity], Locked: false),
            new("Код", "Код", "string", Locked: false),
            new("Артикул", "Артикул", "string", [FunctionalTag.NomenclatureArticle], Locked: false),
            new(UnitCode, "Ед. изм.", "complex", [FunctionalTag.NomenclatureUnit], Locked: false,
                Target: UnitCode, ReferenceOnly: true),
            new("ПапкаВ1С", "Папка в 1С", "string", Locked: false),
            new("КатегорияВ1С", "Категория в 1С", "string", Locked: false),
            OnecReferenceKey,
        ],
        Kind: DocumentTypeKind.Composite, SkipWhenBlocked: true, TypeTags: [FunctionalTag.RoleNomenclature]);

    /// <summary>
    /// Справочник сотрудников (ТЗ CORE-7, TYPE-7.1, TYPE-9.1).
    ///
    /// <para><b>Производный от «Персоны», а не заведённый рядом.</b> TYPE-7.1 требует этого прямо:
    /// иначе у заказчика оказалось бы два справочника людей, и ФИО пришлось бы объявить второй раз
    /// — через релиз это два разных «ФИО» в одной системе.</para>
    ///
    /// <para><b>Чего здесь нет и почему.</b> «Должность» (перечисление) и «Допуски» (массив
    /// составного типа) из примера TYPE-9.1 объявить кодом НЕЛЬЗЯ: перечисление целится в другой
    /// справочник, а массив цель пока не принимает (<see cref="ModuleFieldSpec.Target" /> — только
    /// <c>complex</c>). Их заводит администратор и размечает тэгами — <c>employee.position</c> и
    /// <c>cert.validUntil</c> для этого и заведены. Самого типа «Допуск» в системе нет, и завести
    /// его кодом было бы нечестно: «обязательно отдельным составным типом» из CORE-7.2 — правило
    /// для человека, и проверкой кода оно не становится.</para>
    ///
    /// <para>⚠️ <b>«УчётнаяЗапись» сегодня некому заполнить, и это осознанно.</b> Связь
    /// необязательная (CORE-7), а действия «связать» в этапе 1 нет: ни эндпоинта, ни кнопки — их
    /// некому было бы проверить. Поле заведено запертым, чтобы ключ и тэг существовали с первого
    /// дня: схему заказчика позже переписывать дороже, чем добавить поведение. Что у поля сегодня
    /// РАБОТАЕТ и проверено — замок: подмена значения обычным сохранением карточки отвергается.</para>
    /// </summary>
    public static ModuleTypeSpec Employee { get; } = new(
        TypeOwner.Core,
        EmployeeCode,
        "Сотрудник",
        SchemaEditLevel.Extendable,
        [
            // Табельный номер заводит ядро, а заполняет ЧЕЛОВЕК — отсюда Locked: false. Запертым он
            // не заполнился бы никогда: кода, который его кладёт, нет и не будет.
            // «identity:1» — номер компонента составного ключа: табельный номер идёт первым, ФИО
            // от «Персоны» следом. Запись «код:параметр» разбирает TagCode; так её пишет и ТЗ.
            new("ТабельныйНомер", "Табельный номер", "string",
                [FunctionalTag.Identity + ":1", FunctionalTag.EmployeePersonnelNumber],
                Required: true, Locked: false),

            new("ПринятС", "Принят с", "date", [FunctionalTag.EmployeeEmployedFrom], Locked: false),
            new("УволенС", "Уволен с", "date", [FunctionalTag.EmployeeEmployedTo], Locked: false),

            new("УчётнаяЗапись", "Учётная запись", "string", [FunctionalTag.EmployeeAccount],
                Locked: true),
        ],
        Group: null,
        Kind: DocumentTypeKind.Composite,
        Parent: PersonCode,
        // На чистой установке «Персоны» нет: её заводил человек, а не код. Отказ старта там
        // означал бы, что новая установка не поднимается вовсе; справочник заведётся сам, как
        // только появится родитель. У уже заведённого «Сотрудника» родитель пропасть не вправе —
        // это по-прежнему отказ.
        SkipWhenBlocked: true);

    /// <summary>
    /// Классификатор видов работ (ТЗ CORE-8, TYPE-7.1, TYPE-9).
    ///
    /// <para><b>Скелет от кода, а не «заведёт администратор»</b> — по той же причине, что у
    /// сотрудника: уровень «расширяемый» из CORE-19 держится на происхождении поля, а тип,
    /// заведённый человеком, открыт по определению. Переименуй кто-нибудь ключ «ВходитВИД» — и
    /// работа перестала бы попадать в исполнительную документацию молча, без единого отказа.</para>
    ///
    /// <para><b>Ссылка на единицу измерения — КОДОМ цели</b> (<see cref="UnitCode" />). ТЗ CORE-8
    /// называет единицу обязательной частью классификатора. Виды работ и номенклатура используют
    /// один справочник единиц; его идентификатор в каждой установке свой.</para>
    ///
    /// <para><b>Чего здесь нет.</b> «Варианты» из примера TYPE-9 — не массив у вида, а свой
    /// справочник со ссылкой на вид (<see cref="WorkVariant" />, WORK-49): так у варианта свой
    /// идентификатор, и запрет удалять занятое работает поштучно.</para>
    ///
    /// <para>⚠️ <b>Читающего кода у трёх признаков пока нет</b> — место, материалы и попадание в
    /// ИД спрашивает учёт работ, а он в этапе 2. Поля и тэги заводятся сейчас, чтобы позже не
    /// переписывать схемы у заказчиков; сказано это и в описаниях тэгов в реестре — обещать
    /// разметкой поведение нельзя.</para>
    /// </summary>
    public static ModuleTypeSpec WorkType { get; } = new(
        TypeOwner.Core,
        WorkTypeCode,
        "Вид работы",
        SchemaEditLevel.Extendable,
        [
            // Код и наименование — составной ключ классификатора: по ним позиция сметы и строка
            // отчёта находят вид работы, а не склеиваются по совпадению названия (ТЗ CORE-13 —
            // главная ошибка старой системы, только теперь она была бы в деньгах и сроках).
            new("Код", "Код", "string", [FunctionalTag.Identity + ":1"], Required: true, Locked: false),
            new("Наименование", "Наименование", "string", [FunctionalTag.Identity + ":2"],
                Required: true, Locked: false),

            new(UnitCode, "Ед. изм.", "complex", Required: true, Locked: false,
                Target: UnitCode, ReferenceOnly: true),

            new("ТребуетМесто", "Требует указания места", "boolean",
                [FunctionalTag.WorkRequiresLocation], Locked: false),
            new("ТребуетМатериалы", "Требует указания материалов", "boolean",
                [FunctionalTag.WorkRequiresMaterials], Locked: false),
            new("ВходитВИД", "Попадает в исполнительную документацию", "boolean",
                [FunctionalTag.WorkProducesId], Locked: false),
            new("ПапкаВ1С", "Папка в 1С", "string", Locked: false),
            new("КатегорияВ1С", "Категория в 1С", "string", Locked: false),
            OnecReferenceKey,
        ],
        Group: null,
        Kind: DocumentTypeKind.Composite,
        // Родителя нет — классификатор ни из чего не выводится.
        Parent: null,
        // Справочник единиц проецируется раньше. У старой установки его определение может
        // потребовать отдельного разбора; действующий классификатор при этом сохраняется.
        SkipWhenBlocked: true);

    /// <summary>Код справочника вариантов вида работ — см. <see cref="WorkVariant" />.</summary>
    public const string WorkVariantCode = "ВариантРаботы";

    /// <summary>Ключ ссылки варианта на вид работы. Постоянен: поле ядра не переименовывается.</summary>
    public const string WorkVariantWorkTypeKey = "ВидРаботы";

    /// <summary>Ключ наименования варианта.</summary>
    public const string WorkVariantNameKey = "Наименование";

    /// <summary>
    /// Варианты вида работ (ТЗ WORK-49, CORE-8, TYPE-9; change <c>work-06-work-type-variants</c>):
    /// «в лотке», «в трубе» у «Прокладки кабеля». Строка отчёта называет вид и, если они у вида есть,
    /// вариант.
    ///
    /// <para><b>Ссылка вариант → вид, а не массив вариантов у вида</b> (как в примере TYPE-9). У
    /// варианта свой идентификатор и свой держатель: переименование не рвёт строку отчёта, а запрет
    /// удалять занятое (CORE-34.1) работает поштучно. Схема вида работы у заказчиков при этом не
    /// меняется.</para>
    ///
    /// <para><b>Ссылка на вид — не запертая</b> (<c>Locked: false</c>), хотя постоянна. Замок —
    /// замок ЗНАЧЕНИЯ: запертое поле охрана записи не даёт заполнить даже при заведении, а заводит
    /// вариант человек, через дверь <c>/api/work-variants</c>, той же командой общих данных. Удалить
    /// или переименовать поле не даёт его происхождение («поле ядра», <c>SchemaEditPolicy</c>), а
    /// сменить вид у заведённого варианта — дверь, вместе с запретом общего адреса.</para>
    ///
    /// <para><b>Наименование уникально в пределах ВИДА</b>, и стережёт это дверь, а не ключ
    /// идентичности: ключ строится только из скаляров, ссылку на вид он не видит, и «в лотке» двух
    /// разных видов для него — одна запись.</para>
    /// </summary>
    public static ModuleTypeSpec WorkVariant { get; } = new(
        TypeOwner.Core,
        WorkVariantCode,
        "Вариант работы",
        SchemaEditLevel.Extendable,
        [
            new(WorkVariantWorkTypeKey, "Вид работы", "complex", Required: true, Locked: false,
                Target: WorkTypeCode),
            new(WorkVariantNameKey, "Наименование", "string", [FunctionalTag.Identity + ":1"],
                Required: true, Locked: false),
        ],
        Group: null,
        Kind: DocumentTypeKind.Composite,
        Parent: null,
        // Варианты создаются после видов работ. Если определение видов требует сверки и ещё
        // отсутствует, приложение поднимется и назовёт пропущенную зависимость в журнале.
        SkipWhenBlocked: true);

    /// <summary>
    /// Всё, что ядро объявляет. Порядок значим: родитель и цель ссылки обязаны существовать к
    /// моменту проекции (вариант — после вида работы), и типы ядра объявляются раньше типов модулей
    /// по той же причине.
    /// </summary>
    public static ModuleTypeSpec ClassificationGroup { get; } = new(
        TypeOwner.Core, ClassificationTrees.GroupTypeCode, "Группа", SchemaEditLevel.Closed,
        [
            new(ClassificationTrees.TreeKey, "Дерево", "enum", Required: true, EnumTargetId: ClassificationTrees.EnumId),
            new(ClassificationTrees.ParentKey, "Родитель", "complex", Target: ClassificationTrees.GroupTypeCode,
                ReferenceOnly: true),
        ],
        Kind: DocumentTypeKind.Composite, CanonicalId: ClassificationTrees.GroupTypeId,
        TypeTags: [FunctionalTag.TypeClassificationGroup]);

    public static ClassificationMembershipField WorkTypeMembership { get; } = new(ClassificationTrees.WorkType);

    public static IReadOnlyList<ModuleTypeSpec> All { get; } =
        [Employee, ClassificationGroup, Unit, Nomenclature, WorkType, WorkVariant];

    /// <summary>Проверка пустого заводского определения при восстановлении копии.</summary>
    public static bool IsInitialCatalog(DocumentType type, ModuleTypeSpec spec, IReadOnlyList<DocumentType> all)
    {
        if (type.Code != spec.Code || type.Name != spec.Name || type.Kind != spec.Kind
            || !TypeOwner.IsCore(type.Module) || type.Storage != spec.Storage || type.EditLevel != spec.Level
            || type.Visibility != TypeVisibility.Shared || type.ReadChannels.Count != 0
            || type.ParentId is not null || type.Group != spec.Group || type.IsAbstract || type.AllowsProxy
            || type.PluginBindings.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array
            || type.PluginBindings.RootElement.GetArrayLength() != 0)
            return false;
        var targets = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var field in spec.Fields.Where(field => field.Target is not null))
        {
            var target = all.FirstOrDefault(value => value.Code == field.Target);
            if (target is null) return false;
            targets[field.Key] = target.Id;
        }
        return ModuleTypeProjectionHandler.MatchesInitialSchema(type, spec, targets);
    }
}
