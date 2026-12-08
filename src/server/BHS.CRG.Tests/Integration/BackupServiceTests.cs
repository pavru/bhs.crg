using System.IO.Compression;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

/// <summary>
/// Полнота бэкапа (issue #403, #833). Набор разнесён по вопросам, на которые отвечает:
///
/// <list type="bullet">
/// <item><c>BackupServiceTests.RoundTrip.cs</c> — выгрузили, стёрли, восстановили, сошлось;</item>
/// <item><c>BackupServiceTests.RestoreReport.cs</c> — что копия сообщает о неполных данных;</item>
/// <item><c>BackupServiceTests.Manifest.cs</c> — паспорт копии и оценка её веса.</item>
/// </list>
///
/// <para>Здесь — фикстура и общие помощники. Разбит так же, как сам <c>BackupService</c>
/// (issue #1021): файл открывают, когда копия сломалась, то есть в худший момент.</para>
/// </summary>
[Collection("Integration")]
public partial class BackupServiceTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => DropDataSetFilesAsync();

    private const string AssetBlobPath = "assets/logo.png";
    private static readonly byte[] AssetBytes = [1, 2, 3, 4, 5];

    private static BackupService Backup(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<BackupService>();

    /// <summary>
    /// Оценка веса сходится с настоящим архивом с точностью до сотен байт. Допуск один на все
    /// сверки: он и есть обещание экрана настроек, и разъехаться по тестам ему нельзя.
    /// </summary>
    private static void AssertEstimateMatchesArchive(long estimatedBytes, long actualBytes)
    {
        var diff = Math.Abs(estimatedBytes - actualBytes);
        Assert.True(diff < 256, $"оценка {estimatedBytes} против архива {actualBytes} (разница {diff} байт)");
    }

    /// <summary>Манифест с одними нужными секциями — остальные пустые.</summary>
    private static BackupManifest ManifestWith(
        BackupDocumentType[] documentTypes,
        BackupQualityDocument[]? qualityDocuments = null) =>
        new(SchemaVersion: BackupService.CurrentSchemaVersion,
            AppVersion: BackupService.CurrentAppVersion,
            CreatedAt: DateTimeOffset.UtcNow,
            DocumentTypes: documentTypes,
            Templates: [],
            CatalogEntities: [],
            CommonDataEntries: [],
            QualityDocuments: qualityDocuments);

    /// <summary>Собирает zip из манифеста и восстанавливает — без блобов.</summary>
    private async Task<RestoreReport> ImportManifestAsync(BackupManifest manifest)
    {
        await fixture.ResetDatabaseAsync();
        return await ImportManifestZipAsync(manifest);
    }

    /// <summary>
    /// То же, но БЕЗ очистки: для случаев, где проверяется встреча копии с уже существующими
    /// данными (связки, скан, дубль имени) — очистка снесла бы то самое, ради чего тест написан.
    /// </summary>
    private async Task<RestoreReport> ImportManifestZipAsync(BackupManifest manifest,
        params (string Path, byte[] Bytes)[] files) =>
        await ImportManifestZipAsync(manifest, services => services.GetRequiredService<BackupService>(), files);

    private async Task<RestoreReport> ImportManifestZipAsync(BackupManifest manifest,
        Func<IServiceProvider, BackupService> createBackup, params (string Path, byte[] Bytes)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("manifest.json");
            await using (var w = entry.Open())
                await JsonSerializer.SerializeAsync(w, manifest, new JsonSerializerOptions { WriteIndented = true });

            foreach (var (path, bytes) in files)
            {
                await using var file = zip.CreateEntry($"blobs/{path}").Open();
                await file.WriteAsync(bytes);
            }
        }
        ms.Position = 0;

        using var scope = fixture.Services.CreateScope();
        return await createBackup(scope.ServiceProvider).ImportAsync(ms);
    }
}
