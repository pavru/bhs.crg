using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Generation;

/// <summary>
/// Контекст генерации и его диагностика — в двух корзинах (ТЗ CORE-21; change
/// core-generation-input-one-path, D1).
/// </summary>
/// <param name="Resolution">Диагностика шагов разрешения и висящих ссылок: «контекст не собрался».</param>
/// <param name="Checks">Полнота обязательных, типы значений, документы качества: «собрался, но выпускать
/// нельзя» (ошибки) или «есть о чём сказать» (предупреждения).</param>
public sealed record BuiltGenerationContext(
    GenerationContext Context,
    IReadOnlyList<ResolutionDiagnostic> Resolution,
    IReadOnlyList<ResolutionDiagnostic> Checks)
{
    /// <summary>Обе корзины подряд — в том порядке, в каком их возвращала проверка документа.</summary>
    public IReadOnlyList<ResolutionDiagnostic> All => [.. Resolution, .. Checks];
}

/// <summary>
/// Сборка контекста генерации — ОДНА на генерацию, предпросмотр, проверку документа и отладочный
/// пакет. Прежде семь шагов были написаны четырежды, и копии уже расходились (пакет, например, не
/// собирал диагностику наборов данных вовсе).
///
/// <para>Что останавливает работу, решает вызывающий — выбором корзины, а не фильтром по кодам:
/// генерация отказывает на ошибке в любой, предпросмотр — только в <c>Resolution</c> (иначе он гас бы
/// на каждом незаполненном поле), проверка документа возвращает обе, пакет перечисляет обе в README.</para>
/// </summary>
public interface IGenerationContextBuilder
{
    /// <summary>Справочники схемы — один раз на прогон (см. <see cref="SchemaCatalog" />).</summary>
    Task<SchemaCatalog> LoadSchemasAsync(CancellationToken ct);

    Task<BuiltGenerationContext> BuildAsync(
        DocumentView view, DataAccess access, SchemaCatalog schemas, CancellationToken ct);

    Task<IReadOnlyList<QualityMaterialRow>> ListQualityMaterialsAsync(
        DocumentView view, DataAccess access, bool includeDataSets, CancellationToken ct);
}

public class GenerationContextBuilder(
    IRepository<DocumentType> docTypeRepo,
    IRepository<PrimitiveType> primitiveRepo,
    IEntityResolver entityResolver,
    IDataSetResolver dataSetResolver,
    IQualityLinkResolver qualityLinkResolver
) : IGenerationContextBuilder
{
    public async Task<SchemaCatalog> LoadSchemasAsync(CancellationToken ct)
        => new((await docTypeRepo.GetAllAsync(ct)).ToDictionary(t => t.Id),
               (await primitiveRepo.GetAllAsync(ct)).ToDictionary(t => t.Id));

    public async Task<BuiltGenerationContext> BuildAsync(
        DocumentView view, DataAccess access, SchemaCatalog schemas, CancellationToken ct)
    {
        var resolution = new List<ResolutionDiagnostic>();
        var useMaterialKeys = MaterialIdentity.QualityDocFieldOf(schemas.AllTypes) is not null
            && MaterialIdentity.KeysOf(schemas.AllTypes).Length > 0;
        var context = await ReadInputAsync(view, access, true, useMaterialKeys, resolution, ct);
        QualityAuditSources? sources = null;
        IReadOnlyDictionary<Guid, QualityReferenceInfo>? references = null;
        if (useMaterialKeys)
        {
            var unresolved = new Dictionary<string, object?>(context.Data, context.FieldKeyComparer);
            await entityResolver.ResolveQualityInputRefsAsync(context, view.DocumentSetId, ct);
            var keySchema = new MaterialKeySchema(schemas.AllTypes);
            references = await ReadMaterialReferencesAsync(context, view.DocumentSetId, schemas, keySchema, ct);
            await qualityLinkResolver.InjectResolvedExactAsync(context, view, entityResolver, ct);
            sources = new(unresolved, new Dictionary<string, object?>(context.Data, context.FieldKeyComparer),
                context.QualityReferenceKey);
            RefProvenance.RemoveQualityReferenceMarkers(context);
        }
        else
        {
            // Привязки могли добавить ссылки на каталог ($ref) и в документ без материалов.
            await entityResolver.ResolveContextRefsAsync(context, view.DocumentSetId, ct);
        }
        // Расчётные поля (issue #368): ПОСЛЕ финализации входов, ДО проверок полноты. Цикл — ошибка,
        // ошибка формулы — предупреждение.
        await entityResolver.ResolveComputedFieldsAsync(context, view, resolution, ct);
        var fields = DocumentTypeSchemaReader.EffectiveFields(view.DocumentTypeId, schemas.DocumentTypes);
        // Схема могла измениться между чтениями. У неоднозначного ключа нет поля редактора.
        var schemaKeys = new Dictionary<string, string?>(context.FieldKeyComparer);
        foreach (var field in fields)
            if (!schemaKeys.TryAdd(field.Key, field.Key)) schemaKeys[field.Key] = null;
        // Оставшиеся $ref — ошибки: ссылка на удалённую запись не разрешилась.
        ResolutionScanner.ScanLeftoverRefs(context, resolution,
            key => new ResolutionDiagnosticField(schemaKeys.GetValueOrDefault(key), context.IsExternalField(key),
                context.RequisiteKey(key)));

        var checks = new List<ResolutionDiagnostic>();
        // Полнота обязательных (issue #296, фаза 0b) — ПОСЛЕ полного резолва: обязательность —
        // инвариант генерации, а не сохранения.
        ResolutionScanner.ScanMissingRequired(context, fields, checks);
        // Соответствие значений объявленному типу (issue #461) — предупреждениями: данные накоплены, и
        // половина документов перестала бы выпускаться в тот же день.
        ValueTypeScanner.Scan(context, fields, schemas.DocumentTypes, schemas.Primitives, checks);
        // Материалы без документа качества (issue #585) — предупреждениями: выпуск не блокируем, но и
        // молчать нельзя.
        if (sources is not null)
            QualityLinkScanner.ScanResolved(context, view.DocumentTypeId, schemas, sources, references, checks);

        return new BuiltGenerationContext(context, resolution, checks);
    }

    public async Task<IReadOnlyList<QualityMaterialRow>> ListQualityMaterialsAsync(
        DocumentView view, DataAccess access, bool includeDataSets, CancellationToken ct)
    {
        var schemas = await LoadSchemasAsync(ct);
        var schema = new MaterialKeySchema(schemas.AllTypes);
        var context = await ReadInputAsync(view, access, includeDataSets, true, null, ct);
        await entityResolver.ResolveQualityInputRefsAsync(context, view.DocumentSetId, ct);
        var references = await ReadMaterialReferencesAsync(context, view.DocumentSetId, schemas, schema, ct);
        return QualityMaterialRow.Collect(context, view.DocumentTypeId, schemas.AllTypes, schema, references);
    }

    private async Task<GenerationContext> ReadInputAsync(DocumentView view, DataAccess access, bool includeDataSets,
        bool useMaterialKeys, List<ResolutionDiagnostic>? diagnostics, CancellationToken ct)
    {
        var context = useMaterialKeys
            ? await entityResolver.ResolveForQualityLinksAsync(view, ct)
            : await entityResolver.ResolveAsync(view, ct: ct);
        if (includeDataSets) await dataSetResolver.InjectAsync(context, view, access, diagnostics, ct);
        await entityResolver.ApplyDefaultsAsync(context, view, ct);
        await entityResolver.ResolveEnumLabelsAsync(context, view, ct);
        return context;
    }

    private async Task<IReadOnlyDictionary<Guid, QualityReferenceInfo>?> ReadMaterialReferencesAsync(
        GenerationContext context, Guid setId, SchemaCatalog schemas, MaterialKeySchema schema, CancellationToken ct)
    {
        var refs = schema.HasReferenceFields
            ? context.Data.Values.OfType<JsonElement>()
                .SelectMany(value => MaterialIdentity.ReferenceIdsIn(value, context.QualityReferenceKey)).Distinct().ToArray()
            : [];
        return refs.Length == 0 ? null
            : await entityResolver.ReadQualityReferencesAsync(setId, refs, schemas.DocumentTypes, ct);
    }
}
