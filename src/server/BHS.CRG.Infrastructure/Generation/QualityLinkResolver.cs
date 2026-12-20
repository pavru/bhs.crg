using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Generation;

public class QualityLinkResolver(AppDbContext db) : IQualityLinkResolver
{
    public Task InjectAsync(GenerationContext ctx, DocumentView instance, CancellationToken ct = default) =>
        InjectAsync(ctx, instance, certificateRefs: null, ct);

    /// <summary>Точный подбор после применения привязок к контексту из <c>ResolveForQualityLinksAsync</c>.</summary>
    internal async Task ResolveAndInjectExactAsync(GenerationContext ctx, DocumentView instance, IEntityResolver entity,
        CancellationToken ct = default)
    {
        await entity.ResolveQualityInputRefsAsync(ctx, instance.DocumentSetId, ct);
        await InjectResolvedExactAsync(ctx, instance, entity, ct);
        RefProvenance.RemoveQualityReferenceMarkers(ctx);
    }

    /// <summary>Подбирает сертификаты в раскрытом контексте. Временные метки ещё доступны для сверки.</summary>
    internal Task InjectResolvedExactAsync(GenerationContext ctx, DocumentView instance, IEntityResolver entity,
        CancellationToken ct = default) => InjectAsync(ctx, instance, entity, ct);

    private async Task InjectAsync(GenerationContext ctx, DocumentView instance, IEntityResolver? certificateRefs,
        CancellationToken ct)
    {
        // Поля идентичности материала и целевое поле ссылки берём по функциональным тэгам
        // (material.identity / material.qualityDocLink) из составных типов, а не по именам.
        // Все типы, а не только составные: цепочка наследования разрешается по списку, и обрыв
        // цепочки молча отнял бы у подтипа унаследованные тэги.
        var allTypes = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);

        // Только у типов, способных нести документ качества (issue #569): тэг identity носят и
        // единица измерения, и организация, а сопоставление по «шт» приклеило бы один сертификат
        // ко всем материалам с этой единицей.
        var identityFields = MaterialIdentity.KeysOf(allTypes);
        var targetField = MaterialIdentity.QualityDocFieldOf(allTypes);

        if (identityFields.Length == 0 || targetField is null) return; // тэги не настроены — нечего подмешивать

        // 1-2) связи по всей цепочке комплекта, где узкий уровень побеждает широкий. Алгоритм общий
        //      (issue #624): тот же ответ обязан показывать срез для внешнего агента и системный
        //      набор «Материалы и документы качества».
        var winners = await MaterialQualityChain.WinnersForSetAsync(db, instance.DocumentSetId, ct);
        if (winners.Count == 0) return;

        if (certificateRefs is not null)
        {
            var schema = new MaterialKeySchema(allTypes);
            var scoped = winners.ToDictionary(pair => pair.Key,
                pair => new MaterialCertificateMatch(pair.Value.QualityDocumentId, pair.Value.Scope));
            var selected = new HashSet<Guid>();
            ApplyExact(id =>
            {
                selected.Add(id);
                return null;
            });
            // Раскрываем только выбранные сертификаты отдельно, чтобы сохранить ключи материалов.
            var selectedCertificates = await LoadCertificatesAsync(selected.ToList(), ct);
            if (selectedCertificates.Count == 0) return;
            var certificates = new GenerationContext();
            foreach (var (id, data) in selectedCertificates)
                certificates.Set(id.ToString(), data);
            await certificateRefs.ResolveContextRefsAsync(certificates, instance.DocumentSetId, ct);
            ApplyExact(id => (JsonElement?)certificates.Data.GetValueOrDefault(id.ToString()));
            return;

            void ApplyExact(Func<Guid, JsonElement?> certificate)
            {
                foreach (var key in ctx.Data.Keys.ToArray())
                    if (ctx.Data[key] is JsonElement row && MaterialQualityInjector.TryInjectExact(row, identityFields,
                        targetField, scoped, certificate, new MaterialReferenceContext(
                            schema, schema.ContextFieldType(ctx, instance.DocumentTypeId, key), ctx.QualityReferenceKey),
                        out var injected))
                        ctx.Set(key, injected);
            }
        }

        var byKey = winners.ToDictionary(pair => pair.Key, pair => pair.Value.QualityDocumentId);
        var reqByDoc = await LoadCertificatesAsync(byKey.Values.Distinct().ToList(), ct);
        InjectLegacy(ctx, identityFields, targetField, byKey, reqByDoc);
    }

    private async Task<Dictionary<Guid, JsonElement>> LoadCertificatesAsync(List<Guid> docIds, CancellationToken ct)
    {
        if (docIds.Count == 0) return [];

        // 3) нужные документы — в ТОЙ ЖЕ форме, что даёт развёрнутая instance-ссылка (issue #736):
        //    реквизиты плюс наименование, штамп типа и скан. Раньше здесь клались голые реквизиты,
        //    и один и тот же сертификат выглядел в контексте по-разному в зависимости от того, каким
        //    путём пришёл. Шаблон, написанный на «ссылочную» форму, молча давал пустоту на этой —
        //    в первую очередь на «.Скан», а печать сертификата приложением к акту идёт именно
        //    через связь материала.
        var docs = await db.QualityDocuments.AsNoTracking()
            .Where(d => docIds.Contains(d.Id))
            .ToListAsync(ct);
        return docs.ToDictionary(d => d.Id, d => QualityDocShape.Build(
            d.Requisites.RootElement, d.DisplayName, d.DocumentTypeId,
            d.ScanBlobPath, d.ScanFileName, d.ScanMimeType));
    }

    private static void InjectLegacy(GenerationContext ctx, string[] identityFields, string targetField,
        Dictionary<string, Guid> byKey, Dictionary<Guid, JsonElement> reqByDoc)
    {
        // 4) проход по контексту: каждому объекту с совпавшей идентичностью проставляем
        //    TargetField = реквизиты документа (вложенные $ref разрешит второй проход).
        //    Сам обход — в MaterialQualityInjector: он рекурсивный, потому что материалы бывают
        //    не только массивом верхнего уровня (union-обёртка АОСР, issue #648).
        foreach (var key in ctx.Data.Keys.ToList())
        {
            if (ctx.Data[key] is not JsonElement el) continue;
            if (MaterialQualityInjector.TryInject(el, identityFields, targetField, byKey, reqByDoc, out var injected))
                ctx.Set(key, injected);
        }
    }
}
