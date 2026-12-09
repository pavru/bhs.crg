using BHS.CRG.Application.DataSets;
using System.Text.Json;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using Mediator;

namespace BHS.CRG.Application.Documents;

// --- DocumentType ---
/// <param name="Module">Владелец типа (ТЗ CORE-18). Умолчание — ЯДРО, и оно не «лишь бы что»:
/// тип, заведённый не модулем, принадлежит экземпляру целиком и не исчезает из редактора при
/// выключении модуля. Адрес создания умолчанием не пользуется — он требует владельца явно и
/// отказывает без него, потому что там выбор делает человек.</param>
public record CreateDocumentTypeCommand(string Name, string Code, DocumentTypeKind Kind, Guid? ParentId, JsonDocument Schema, string Module = TypeOwner.Core, bool IsAbstract = false) : IRequest<DocumentType>;
public record SetDocumentTypeOwnerCommand(Guid Id, string Module) : IRequest<DocumentType>;
public record UpdateDocumentTypeCommand(Guid Id, string Name, string Code, Guid? ParentId) : IRequest<DocumentType>;
public record FieldKeyRename(string OldKey, string NewKey);
public record UpdateDocumentTypeSchemaCommand(Guid Id, JsonDocument Schema,
    IReadOnlyList<FieldKeyRename?>? FieldKeyRenames = null) : IRequest<DocumentType>;
public record SetDocumentTypeAbstractCommand(Guid Id, bool IsAbstract) : IRequest<DocumentType>;
public record SetDocumentTypeAllowsProxyCommand(Guid Id, bool AllowsProxy) : IRequest<DocumentType>;
public record SetDocumentTypeGroupCommand(Guid Id, string? Group) : IRequest<DocumentType>;
public record DeleteDocumentTypeCommand(Guid Id) : IRequest;
public record ListDocumentTypesQuery(DocumentTypeKind? Kind = null) : IRequest<IReadOnlyList<DocumentType>>;
public record GetDocumentTypeQuery(Guid Id) : IRequest<DocumentType?>;

/// Использование типа документа (issue #275) — чем занят тип, из-за чего его нельзя удалить.
/// Показывается проактивно (до попытки удаления); те же проверки, что и guard удаления.
public record GetDocumentTypeUsageQuery(Guid Id) : IRequest<DocumentTypeUsage>;

public record DocumentTypeUsage(IReadOnlyList<DocumentTypeUsageReason> Reasons)
{
    public bool InUse => Reasons.Count > 0;
}

/// Одна причина занятости: Kind — машинный вид, Label — человекочитаемо, Count — сколько (0 для
/// булева признака вроде «профиль уровня»), Names — примеры имён (для видов, где они уместны).
public record DocumentTypeUsageReason(string Kind, string Label, int Count, IReadOnlyList<string> Names);

/// Аудит типа (issue #348): расхождения данных существующих инстансов (и подтипов) с ТЕКУЩЕЙ
/// эффективной схемой. Read-only отчёт; исправления — отдельной командой (фаза 2).
public record AuditDocumentTypeQuery(Guid TypeId) : IRequest<DocumentTypeAuditReport>;

public record DocumentTypeAuditReport(Guid TypeId, string TypeName, int InstanceCount, IReadOnlyList<AuditFinding> Findings);

/// Одно расхождение конкретного инстанса: Code (orphan-key/type-mismatch), Severity ("Warning"/"Error"),
/// Path (JSON-путь в данных), Message. InstanceId/InstanceName — где найдено.
public record AuditFinding(Guid InstanceId, string InstanceName, string Code, string Severity, string Path, string Message);

/// Аудит ОДНОГО инстанса (issue #352) — пользовательский режим: юзер «лечит» свой документ без
/// админа. Те же расхождения, что и типовой аудит, но для конкретного инстанса.
public record AuditInstanceQuery(Guid InstanceId) : IRequest<IReadOnlyList<AuditFinding>>;

/// Миграция ключа поля в данных всех инстансов типа (и подтипов) при переименовании ключа в схеме
/// (issue #357): переносит значение старый→новый ключ (только в пустую цель), атомарно. Возвращает
/// число перенесённых инстансов. Композиция «rename в схеме × rename в данных» (переиспользует JsonPathEditor).
public record MigrateFieldKeyCommand(Guid TypeId, string OldKey, string NewKey) : IRequest<MigrateFieldKeyResult>;

/// <summary>
/// Что перенесено (issue #737). Держателей ключа поля три, и раньше отвечали числом только про
/// первого — привязки молча оставались на старом ключе.
/// </summary>
/// <param name="Instances">Документов и записей, где значение переехало на новый ключ.</param>
/// <param name="Bindings">Привязок наборов данных (целевое поле или ключ маппинга).</param>
/// <param name="Templates">Шаблонов привязок типа.</param>
public record MigrateFieldKeyResult(int Instances, int Bindings, int Templates);

/// Применение исправлений аудита (issue #350). Мутирует реквизиты инстансов по JSON-пути, атомарно
/// (одна SaveChanges). Батч = список фиксов; фронт разворачивает «применить ко всем» в per-instance.
public record ApplyAuditFixesCommand(IReadOnlyList<AuditFix> Fixes) : IRequest<ApplyAuditFixesResult>;

/// Одно исправление: Action = "remove" (удалить осиротевший ключ / очистить невалидное),
/// "rename" (переместить значение в поле схемы TargetKey, только если цель пуста) или
/// "coerce" (привести значение к объявленному типу поля, issue #643). Path — JSON-путь.
public record AuditFix(Guid InstanceId, string Action, string Path, string? TargetKey = null);

public record ApplyAuditFixesResult(int Applied, int Skipped, IReadOnlyList<AuditFixOutcome> Outcomes);

/// Итог одного исправления: применено ли, причина пропуска, старое значение (журнал для отката вручную).
public record AuditFixOutcome(Guid InstanceId, string Path, string Action, bool Applied, string? Reason, string? OldValue);

// --- Construction ---
public record CreateConstructionCommand(string Name, Guid UserId) : IRequest<Construction>;
public record RenameConstructionCommand(Guid Id, string Name) : IRequest<Construction>;
/// <param name="TimeZoneId">IANA-идентификатор или null — «как у компании» (ТЗ CORE-5, issue #960).</param>
public record SetConstructionTimeZoneCommand(Guid Id, string? TimeZoneId) : IRequest<Construction>;

/// <summary>Внешний идентификатор стройки — парой «система + код» (ТЗ CORE-5, issue #960).</summary>
public record SetConstructionExternalIdCommand(Guid Id, string? System, string? Code) : IRequest<Construction>;

public record DeleteConstructionCommand(Guid Id) : IRequest;
public record GetConstructionQuery(Guid Id) : IRequest<Construction?>;
public record ListConstructionsQuery(Guid UserId) : IRequest<IReadOnlyList<Construction>>;

// --- Section ---
public record GetSectionQuery(Guid Id) : IRequest<Section?>;
public record CreateSectionCommand(Guid ConstructionId, string Name) : IRequest<Section>;
public record RenameSectionCommand(Guid Id, string Name) : IRequest<Section>;
public record DeleteSectionCommand(Guid Id) : IRequest;

// --- DocumentSet ---
public record CreateDocumentSetCommand(Guid SectionId, string Name) : IRequest<DocumentSet>;
public record RenameDocumentSetCommand(Guid Id, string Name) : IRequest<DocumentSet>;
public record DeleteDocumentSetCommand(Guid Id) : IRequest;
public record GetDocumentSetQuery(Guid Id) : IRequest<DocumentSet?>;
public record ListAvailableInstancesQuery(Guid SetId) : IRequest<IReadOnlyList<DomainObject>>;

// --- DocumentInstance ---
public record AddDocumentToSetCommand(Guid DocumentSetId, Guid DocumentTypeId) : IRequest<DomainObject>;
public record ReorderDocumentInstancesCommand(Guid SetId, IReadOnlyList<Guid> OrderedInstanceIds) : IRequest<DocumentSet>;
public record RenameDocumentInstanceCommand(Guid Id, string? Name) : IRequest<DomainObject>;
public record DeleteDocumentInstanceCommand(Guid Id) : IRequest;
/// Дублировать документ в ТОТ ЖЕ комплект (issue #283, фаза B): клон в конец, «Копия …»,
/// все ссылки/_baseRef сохраняются (тот же scope), свежий черновик без PDF.
public record DuplicateDocumentInstanceCommand(Guid InstanceId) : IRequest<DomainObject>;

// --- Копирование в другой комплект (issue #283, фаза C) ---
/// Стратегия обработки исходящих ссылок при копировании/переносе в ДРУГОЙ комплект.
public enum CopyStrategy
{
    /// «Умная очистка» (дефолт): flatten `_baseRef`, стрип `$ref:document/instance`, оставить `$ref:catalog`.
    SmartCleanup,
    // Snapshot (независимый снимок) — фаза C2, пока не реализован.
}

/// Одно предупреждение о воздействии на ссылки (сгруппировано по виду; Names — примеры полей).
public record CopyWarning(string Kind, string Label, int Count, IReadOnlyList<string> Names);

/// Результат копирования: созданный документ + предупреждения о затронутых ссылках.
public record CopyResult(DomainObject Instance, IReadOnlyList<CopyWarning> Warnings);

/// Скопировать документ в другой комплект (оригинал остаётся).
public record CopyDocumentToSetCommand(Guid SourceId, Guid TargetSetId, CopyStrategy Strategy) : IRequest<CopyResult>;

/// Dry-run: какие ссылки затронет копирование/перенос — для превью в диалоге ДО подтверждения.
public record PreviewCopyDocumentQuery(Guid SourceId, Guid TargetSetId, CopyStrategy Strategy) : IRequest<IReadOnlyList<CopyWarning>>;

// --- Перенос в другой комплект (issue #283, фаза D) ---
/// Перенести документ в другой комплект (уходит из текущего). Блокируется, если на него ссылаются
/// (входящий guard, как удаление #269); при переносе — тот же скраб исходящих ссылок, что и copy;
/// сгенерированные PDF сбрасываются (контекст резолва сменился).
public record MoveDocumentToSetCommand(Guid SourceId, Guid TargetSetId, CopyStrategy Strategy) : IRequest<CopyResult>;

/// Превью переноса: затронутые ссылки (как copy) + имена объектов, из-за которых перенос заблокирован.
public record MovePreview(IReadOnlyList<CopyWarning> Warnings, IReadOnlyList<string> BlockedBy);
public record PreviewMoveDocumentQuery(Guid SourceId, Guid TargetSetId, CopyStrategy Strategy) : IRequest<MovePreview>;
public record UpdateRequisitesCommand(Guid InstanceId, JsonDocument Requisites) : IRequest<DomainObject>;
public record UpdatePluginDataCommand(Guid InstanceId, JsonDocument PluginData) : IRequest<DomainObject>;
public record GetDocumentInstanceQuery(Guid Id) : IRequest<DomainObject?>;
public record SetDocumentTemplateCommand(Guid InstanceId, Guid? TemplateId) : IRequest<DomainObject>;

/// <summary>Набор выбранных шаблонов для мульти-генерации (JSON-массив Guid или null — тогда один дефолт).</summary>
public record SetDocumentTemplatesCommand(Guid InstanceId, string? TemplateIds) : IRequest<DomainObject>;

/// <summary>Переопределения значений параметров шаблона на документе (JSON-объект {idШаблона:{имя:значение}} или null; ключ — шаблон типа документа, иначе 400, issue #1960).</summary>
public record SetDocumentTemplateParamsCommand(Guid InstanceId, string? Params) : IRequest<DomainObject>;

// --- CommonDataEntry ---
/// <param name="CreateAnyway">
/// «Такая запись есть в архиве — создать всё равно» (issue #1185). Без него создание записи, чей ключ
/// идентичности совпал с архивной (и ни с одной действующей), отвергается
/// <see cref="BHS.CRG.Domain.Common.ArchivedTwinException" />. Умолчание — отказ: согласие на дубль
/// обязан назвать тот, кто создаёт.
/// </param>
/// <param name="RefsStandIn">
/// Объект (документ или запись), из которого значение ВЫНОСЯТ в общие данные. Ссылки, сохранённые в
/// нём, правило архива считает стоявшими: их переносят, а не выбирают.
/// </param>
public record CreateCommonDataEntryCommand(
    string DisplayName, Guid CompositeTypeId, JsonDocument Data,
    CatalogScope Scope, Guid? ScopeId, IReadOnlyList<string>? Aliases = null,
    bool CreateAnyway = false, Guid? RefsStandIn = null) : IRequest<DomainObject>;

/// <summary>
/// Какие из названных записей — в архиве (issue #1185). Для ПОКАЗА уже стоящих ссылок: форма
/// документа помечает плитку «в архиве», а в списке выбора этой записи уже нет, и узнать о ней там
/// нечем. Отвечает идентификаторами, без данных: вопрос задаёт каждая открытая форма.
/// </summary>
public sealed record ArchivedAmongQuery(IReadOnlyCollection<Guid> Ids) : IRequest<IReadOnlyList<Guid>>;

/// <param name="Access">
/// В чьих правах читаются привязанные наборы при сохранении (ТЗ CORE-24.1, issue #965): сохранение
/// записи подмешивает в её данные РЕЗОЛВНУТЫЕ строки привязок, то есть читает наборы. Параметр
/// обязателен и здесь — иначе путь записи стал бы самым удобным способом прочитать набор чужими
/// правами.
/// </param>
/// <param name="Seen">
/// Версия записи, по которой правку собрали (issue #1214), — <c>DomainObject.Version</c> из ответа
/// чтения. Обязательна: правка заменяет запись ЦЕЛИКОМ, и без версии из двух открытых форм молча
/// побеждала сохранённая последней. С устаревшей — <c>ConflictException</c>.
/// </param>
public record UpdateCommonDataEntryCommand(Guid Id, string DisplayName, JsonDocument Data,
    DataAccess Access, string Seen, IReadOnlyList<string>? Aliases = null) : IRequest<DomainObject>;

public record DeleteCommonDataEntryCommand(Guid Id) : IRequest;

/// <summary>
/// Удалить запись, которую держат ТОЛЬКО данные выключенного или снятого модуля, — потеряв эти
/// ссылки (issue #1187). Строгий отказ удаления действует и при выключенном модуле, а открыть его
/// данные и убрать ссылку негде: без этого выхода такая запись не удаляется никогда.
///
/// <para>Отдельная команда, а не признак у обычного удаления: у того три отправителя, и один из них —
/// порт модуля. Признак дал бы принудительное удаление каждому из них. Эту команду создаёт один
/// адрес, закрытый своим правом.</para>
///
/// <para>Отказы ядра она не обходит: тело удаления у обоих путей одно, различается только вопрос к
/// держателям.</para>
/// </summary>
/// <param name="References">
/// Сколько ссылок будет потеряно — как это число увидел человек. Не совпало с нынешним — отказ:
/// подтверждено не то, что удаляется.
/// </param>
public record PurgeHeldRecordCommand(Guid Id, int References) : IRequest<PurgedRecord>;

/// <param name="Untraceable">Сколько из потерянных ссылок не покажет ни один модуль.</param>
public sealed record PurgedRecord(Guid Id, string Name, int References, int Untraceable);

/// <summary>
/// Одна запись общих данных по идентификатору (issue #520).
///
/// Раньше эндпоинт <c>/{id}</c> звал список без фильтров и искал нужную запись в памяти — то есть
/// вычитывал весь каталог (у нас это мегабайты картинок) ради одной записи. С отсечением тяжёлых
/// листьев в списке такой обходной путь стал бы вдобавок НЕВЕРНЫМ: по нему пришла бы обрезанная
/// запись, а этот эндпоинт кормит редактор.
/// </summary>
public record GetCommonDataEntryQuery(Guid Id) : IRequest<DomainObject?>;

/// <param name="For">Зачем список: выбор архивные записи скрывает, показ — отдаёт с признаком
/// (issue #1185). Обязателен и стоит первым: умолчания у этого решения нет, см.
/// <see cref="RecordsFor" />.</param>
public record ListCommonDataEntriesQuery(
    RecordsFor For,
    CatalogScope? Scope = null,
    Guid? ScopeId = null,
    Guid? CompositeTypeId = null,
    IReadOnlyCollection<Guid>? Ids = null) : IRequest<IReadOnlyList<DomainObject>>;

/// <summary>
/// Возвращает все записи каталога, доступные для данного комплекта,
/// с учётом иерархии скоупов: Set → Section → Construction → System.
/// </summary>
public record ResolveCommonDataForSetQuery(Guid SetId, RecordsFor For, Guid? CompositeTypeId = null)
    : IRequest<IReadOnlyList<CommonDataEntryWithScope>>;

/// <summary>
/// Записи общих данных, видимые из ЛЮБОГО скопа (issue #82): резолвит полную родительскую цепочку
/// (Set→Section→Construction→System) — в отличие от <see cref="ResolveCommonDataForSetQuery"/>,
/// который стартует только с комплекта. Нужен, чтобы из раздел/строечного объекта ссылаться на
/// объекты более широких уровней.
/// </summary>
/// <param name="ArchivedOnly">Только архивные записи — раздел «В архиве» окна выбора (issue #1185).
/// Имеет смысл лишь с показом: у выбора архивных нет, и ответ был бы пуст.</param>
public record ResolveCommonDataForScopeQuery(
    CatalogScope Scope, Guid? ScopeId, RecordsFor For, Guid? CompositeTypeId = null, bool ArchivedOnly = false)
    : IRequest<IReadOnlyList<CommonDataEntryWithScope>>;

public record CommonDataEntryWithScope(
    Guid Id,
    string DisplayName,
    Guid CompositeTypeId,
    JsonDocument Data,
    CatalogScope Scope,
    Guid? ScopeId,
    int Priority,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Archived,
    string Version);
