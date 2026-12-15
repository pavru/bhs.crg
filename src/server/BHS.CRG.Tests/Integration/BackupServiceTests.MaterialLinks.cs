using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    /// <summary>
    /// Восстановление НА ЖИВУЮ систему, где тот же материал уже связан своей строкой.
    ///
    /// У связок есть уникальный индекс по (уровень, носитель, ключ материала), а идентификаторы у
    /// двух систем свои. Раскладывай мы связки по одному лишь Id — вставка упёрлась бы в него, и
    /// это не «пропустим одну строку»: 23505 откатывает ВСЮ транзакцию восстановления, то есть
    /// администратор получает пустую систему и сообщение про нарушение ограничения. Проверяем
    /// именно этот путь: копия одной установки поверх работающей другой.
    /// </summary>
    [Fact]
    public async Task FullBackup_RestoresOntoLiveSystem_WithSameMaterialLinkedById()
    {
        var typeId = Guid.NewGuid();
        var constructionId = Guid.NewGuid();
        var sectionId = Guid.NewGuid();
        var setId = Guid.NewGuid();
        var qualityDocId = Guid.NewGuid();
        var sourceLinkId = Guid.NewGuid();
        const string materialKey = "кабель ВВГнг 3х2,5";

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(DocumentType.Restore(
                typeId, "Сертификат", $"cert-{Guid.NewGuid():N}", DocumentTypeKind.Document, null,
                JsonDocument.Parse("""{"fields":[]}"""), JsonDocument.Parse("{}"),
                false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false));
            db.Constructions.Add(Construction.Restore(constructionId, "Стройка", Guid.NewGuid(), null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            db.Sections.Add(Section.Restore(sectionId, constructionId, "Раздел", null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            db.DocumentSets.Add(DocumentSet.Restore(setId, sectionId, "Комплект", null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            db.QualityDocuments.Add(QualityDocument.Restore(
                qualityDocId, typeId, "Сертификат на кабель", JsonDocument.Parse("{}"),
                CatalogScope.System, null, QualityDocSource.Manual, null, null, null, null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            db.MaterialQualityLinks.Add(MaterialQualityLink.Restore(
                sourceLinkId, CatalogScope.Set, setId, materialKey, "Кабель", qualityDocId,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            await new MaterialLinkHistory(db).StageAsync(new Dictionary<Guid, MaterialLinkSnapshot?>
            {
                [sourceLinkId] = new(typeId, [0]),
            }, default);
            await db.SaveChangesAsync();
        }

        byte[] zipBytes;
        using (var scope = fixture.Services.CreateScope())
        {
            var (zip, _) = await Backup(scope).ExportAsync(BackupScope.Full);
            await using var _zipHandle = zip;
            using var ms = new MemoryStream();
            await zip.CopyToAsync(ms);
            zipBytes = ms.ToArray();
        }

        // Целевая система: тот же материал в том же комплекте связан ДРУГОЙ строкой — так и
        // выглядит установка, которая жила своей жизнью.
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.MaterialQualityLinks.RemoveRange(db.MaterialQualityLinks);
            await db.SaveChangesAsync();
            db.MaterialQualityLinks.Add(MaterialQualityLink.Restore(
                Guid.NewGuid(), CatalogScope.Set, setId, materialKey, "Кабель (местная связка)",
                qualityDocId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        RestoreReport report;
        using (var scope = fixture.Services.CreateScope())
            report = await Backup(scope).ImportAsync(new MemoryStream(zipBytes));

        Assert.True(report.Success, string.Join("; ", report.Warnings));

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var links = await db.MaterialQualityLinks
                .Where(l => l.ScopeId == setId && l.MaterialKey == materialKey).ToListAsync();
            // Ровно одна связка: копия поправила ту, что была, а не завела вторую на тот же материал.
            var link = Assert.Single(links);
            Assert.Equal(qualityDocId, link.QualityDocumentId);
            var snapshots = await new MaterialLinkHistory(db).ReadAsync([sourceLinkId, link.Id], default);
            var restored = Assert.Single(snapshots);
            Assert.Equal(link.Id, restored.Key);
            Assert.Equal(typeId, restored.Value.MaterialTypeId);
            Assert.Equal([0], Assert.IsType<int[]>(restored.Value.ArticleSlots));
        }
    }
}
