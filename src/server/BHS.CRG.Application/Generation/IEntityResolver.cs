using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Generation;

public sealed record QualityReferenceInfo(Guid TypeId, string? DisplayName, string? NameInData)
{
    public string? EffectiveName => DisplayName ?? NameInData;
}

public readonly record struct QualityReferenceNameKey(int Slot, Guid Id, Guid? Target);
public readonly record struct QualityCatalogName(Guid Target, string Name);
public readonly record struct QualityCatalogCard(Guid Id, Guid TypeId);

/// <summary>
/// Разворачивает ссылки ($ref) и наследование (_baseRef) в реквизитах документа.
/// Принимает <see cref="DocumentView"/>, разрешает ссылки на сущности каталога,
/// возвращает собранный GenerationContext.
/// </summary>
public interface IEntityResolver
{
    /// <param name="keepRefProvenance">
    /// Пометить развёрнутые ссылки идентификатором того, ЧТО развернулось (issue #594, #595):
    /// <see cref="RefProvenance.EntryIdKey"/> у записи каталога, <see cref="RefProvenance.InstanceIdKey"/>
    /// у документа. Внешний снимок сохраняет доступные поля карточки при повреждённой основе.
    ///
    /// По умолчанию выключено, и это не осторожность ради осторожности: генерация PDF отдаёт
    /// результат резолва прямо в data.json шаблона, а sync-on-save общих данных — в БД. Служебный
    /// ключ, никому там не нужный, попал бы и туда, и туда. Просит его внешнее чтение (MCP), где по
    /// одинаковым карточкам иначе не понять, одна это организация или три разных.
    /// </param>
    Task<GenerationContext> ResolveAsync(DocumentView instance, bool keepRefProvenance = false,
        CancellationToken ct = default);

    /// <summary>Включает временные метки записей и типов маппинга для подбора сертификатов.</summary>
    Task<GenerationContext> ResolveForQualityLinksAsync(DocumentView instance, CancellationToken ct = default)
        => ResolveAsync(instance, ct: ct);

    /// <summary>Названия и фактические типы записей, видимых из комплекта.</summary>
    Task<IReadOnlyDictionary<Guid, QualityReferenceInfo>> ReadQualityReferencesAsync(Guid setId, Guid[] ids,
        IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct);

    /// <summary>Фактические типы видимых карточек для сравнения ссылок по UUID.</summary>
    Task<IReadOnlyDictionary<Guid, Guid>> ReadQualityReferenceTypesAsync(Guid setId, Guid[] ids, CancellationToken ct);

    /// <summary>Имена без тёзок в объявленной цели поля или среди общих целей позиции без типа.</summary>
    Task<IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>>> ReadUniqueQualityReferenceNamesAsync(Guid setId,
        IReadOnlyDictionary<QualityReferenceNameKey, Guid> referenceTypes,
        IReadOnlyDictionary<int, HashSet<Guid>> catalogTypes, IReadOnlyList<DocumentType> types, CancellationToken ct);

    /// <summary>Для прежних имён в объявленном справочнике null означает тёзок, отсутствие ключа — отсутствие карточек.</summary>
    Task<IReadOnlyDictionary<QualityCatalogName, QualityCatalogCard?>> ReadQualityCatalogNamesAsync(Guid setId,
        IReadOnlySet<QualityCatalogName> names, IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct);

    /// <summary>Раскрывает ссылки, добавленные привязками, включая остаток цепочки после первого прохода.</summary>
    async Task ResolveQualityInputRefsAsync(GenerationContext context, Guid setId, CancellationToken ct)
    {
        await ResolveContextRefsAsync(context, setId, ct);
        await ResolveContextRefsAsync(context, setId, ct);
    }

    /// <summary>
    /// Повторно разрешает $ref-ссылки в уже собранном контексте. Применяется после
    /// инъекции наборов данных, которые могут добавить ссылки на каталог ($ref) —
    /// например, в составные поля элементов массива. Идемпотентно для уже
    /// разрешённых данных.
    /// </summary>
    Task ResolveContextRefsAsync(GenerationContext ctx, Guid documentSetId, CancellationToken ct = default);

    /// <summary>
    /// Заполняет defaultValue из схемы типа документа (issue #53) для полей, у которых ещё НЕТ значения
    /// в контексте — ни из реквизитов инстанса, ни после инъекции наборов данных (привязок). Приоритет:
    /// значение инстанса > значение биндинга > defaultValue схемы > пусто. Вызывать ПОСЛЕ
    /// IDataSetResolver.InjectAsync (иначе биндинг не успеет "победить"). Только скалярные поля —
    /// составные/табличные (complex/array/doc-ref/doc-array/file/image) не трогает.
    /// </summary>
    Task ApplyDefaultsAsync(GenerationContext ctx, DocumentView instance, CancellationToken ct = default);

    /// <summary>
    /// Резолвит enum-поля реквизитов из кода (хранится в контексте) в отображаемое имя EnumType
    /// (issue #59) — иначе в PDF попадёт сырой код вместо человекочитаемого текста. Вызывать ПОСЛЕ
    /// ApplyDefaultsAsync (иначе default-значение enum-поля не получит резолва). Толерантно: код без
    /// совпадения в реестре остаётся как есть. Только верхнеуровневые скалярные поля.
    /// </summary>
    Task ResolveEnumLabelsAsync(GenerationContext ctx, DocumentView instance, CancellationToken ct = default);

    /// <summary>
    /// Вычисляет расчётные поля (issue #368, фаза 1 — верхний уровень) и инжектит их значения в контекст.
    /// Вызывать ПОСЛЕ ResolveEnumLabels/ResolveContextRefs (входы формул финальны), ДО ScanMissingRequired/
    /// TypeStamper. Диагностики: цикл → Error, ошибка выражения → Warning (генерацию не блокирует).
    /// </summary>
    Task ResolveComputedFieldsAsync(GenerationContext ctx, DocumentView instance,
        List<ResolutionDiagnostic> diagnostics, CancellationToken ct = default);
}
