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
        // Привязки могут добавить целые карточки как $ref. Раскрываем их с UUID до подбора.
        await entity.ResolveContextRefsAsync(ctx, instance.DocumentSetId, ct);
        // Повторный проход может дойти до поля, оставшегося за пределом первой цепочки.
        await entity.ResolveContextRefsAsync(ctx, instance.DocumentSetId, ct);
        await InjectAsync(ctx, instance, entity, ct);
        RefProvenance.RemoveQualityReferenceMarkers(ctx);
    }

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

        // 3) нужные документы — в ТОЙ ЖЕ форме, что даёт развёрнутая instance-ссылка (issue #736):
        //    реквизиты плюс наименование, штамп типа и скан. Раньше здесь клались голые реквизиты,
        //    и один и тот же сертификат выглядел в контексте по-разному в зависимости от того, каким
        //    путём пришёл. Шаблон, написанный на «ссылочную» форму, молча давал пустоту на этой —
        //    в первую очередь на «.Скан», а печать сертификата приложением к акту идёт именно
        //    через связь материала.
        //
        var docIds = winners.Values.Select(link => link.QualityDocumentId).Distinct().ToList();
        var docs = await db.QualityDocuments.AsNoTracking()
            .Where(d => docIds.Contains(d.Id))
            .ToListAsync(ct);
        var reqByDoc = docs.ToDictionary(d => d.Id, d => QualityDocShape.Build(
            d.Requisites.RootElement, d.DisplayName, d.DocumentTypeId,
            d.ScanBlobPath, d.ScanFileName, d.ScanMimeType));

        // 4) проход по контексту: каждому объекту с совпавшей идентичностью проставляем
        //    TargetField = реквизиты документа.
        //    Сам обход — в MaterialQualityInjector: он рекурсивный, потому что материалы бывают
        //    не только массивом верхнего уровня (union-обёртка АОСР, issue #648).
        if (certificateRefs is not null)
        {
            // Раскрываем реквизиты сертификатов вне контекста материалов. Новый проход по материалам
            // после подбора мог бы изменить ключ, по которому только что выбрали сертификат.
            var certificates = new GenerationContext();
            foreach (var (id, data) in reqByDoc)
                certificates.Set(id.ToString(), data);
            await certificateRefs.ResolveContextRefsAsync(certificates, instance.DocumentSetId, ct);
            foreach (var id in reqByDoc.Keys.ToArray())
                reqByDoc[id] = (JsonElement)certificates.Data[id.ToString()]!;

            var schema = new MaterialKeySchema(allTypes);
            var scoped = winners.ToDictionary(pair => pair.Key,
                pair => new MaterialCertificateMatch(pair.Value.QualityDocumentId, pair.Value.Scope));
            InjectRows((key, row) => MaterialQualityInjector.TryInjectExact(row, identityFields, targetField, scoped,
                reqByDoc, schema, schema.ContextFieldType(ctx, instance.DocumentTypeId, key), ctx.QualityReferenceKey,
                out var injected) ? injected : null);
        }
        else
        {
            var byKey = winners.ToDictionary(pair => pair.Key, pair => pair.Value.QualityDocumentId);
            InjectRows((_, row) => MaterialQualityInjector.TryInject(row, identityFields, targetField, byKey,
                reqByDoc, out var injected) ? injected : null);
        }

        void InjectRows(Func<string, JsonElement, JsonElement?> inject)
        {
            foreach (var key in ctx.Data.Keys.ToArray())
                if (ctx.Data[key] is JsonElement row && inject(key, row) is { } injected)
                    ctx.Set(key, injected);
        }
    }
}
