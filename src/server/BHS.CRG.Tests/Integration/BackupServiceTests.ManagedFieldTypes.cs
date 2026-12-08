using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Fact]
    public async Task ManagedFieldTypes_RestoreLegacyAndDisabledOwnerWithoutAllowingReplacement()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var disabled = scope.ServiceProvider.GetRequiredService<ModuleRegistry>().Disabled[0].Code;
        var primitive = ManagedFieldTypeTests.Primitive(disabled);
        var enumeration = ManagedFieldTypeTests.Enumeration(disabled, SchemaEditLevel.Closed);
        var declarations = new FieldTypeDeclarations([primitive, enumeration]);
        await FieldTypeProjector.ProjectAsync(db, [primitive, enumeration], default);
        var regular = EnumType.Create("Локальная подпись", "regular", null, JsonDocument.Parse("[]"));
        db.EnumTypes.Add(regular);
        await db.SaveChangesAsync();

        var backup = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var savedPrimitive = Assert.Single(backup.PrimitiveTypes!, type => type.Id == primitive.Id);
        Assert.Equal(disabled, savedPrimitive.Module);
        Assert.True(savedPrimitive.IsSystemManaged);
        var savedEnum = Assert.Single(backup.EnumTypes!, type => type.Id == enumeration.Id);
        Assert.Equal(nameof(SchemaEditLevel.Closed), savedEnum.EditLevel);

        var legacy = backup with
        {
            PrimitiveTypes = [savedPrimitive with { Module = null, EditLevel = null, IsSystemManaged = null }],
            EnumTypes = [.. backup.EnumTypes!.Select(type => type with
            {
                Module = null,
                EditLevel = null,
                IsSystemManaged = null,
                Name = type.Id == regular.Id ? "Подпись из копии" : type.Name,
            })],
        };
        var report = await ImportManifestZipAsync(legacy, CreateBackup);
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        Assert.Equal("Подпись из копии", (await db.EnumTypes.AsNoTracking().SingleAsync(type => type.Id == regular.Id)).Name);

        var changed = JsonSerializer.Deserialize<JsonElement>("""{"minLength":8}""");
        var refused = await ImportManifestZipAsync(legacy with
        {
            PrimitiveTypes = [savedPrimitive with { Constraints = changed }],
        }, CreateBackup);
        Assert.False(refused.Success);
        var protectedRow = await db.PrimitiveTypes.AsNoTracking().SingleAsync(type => type.Id == primitive.Id);
        Assert.Equal("{}", protectedRow.Constraints.RootElement.GetRawText());

        // Подмена объявления останавливает импорт до записи любой секции или файла.
        var unrelatedId = Guid.NewGuid();
        var unrelated = savedPrimitive with
        {
            Id = unrelatedId, Code = "ordinary", Module = "core", EditLevel = "Open", IsSystemManaged = false,
        };
        var forged = savedEnum with { Module = "core" };
        const string blobPath = "assets/managed-fields-refused.txt";
        var atomicRefusal = await ImportManifestZipAsync(legacy with
        {
            PrimitiveTypes = [unrelated],
            EnumTypes = [forged],
        }, CreateBackup, (blobPath, [1, 2, 3]));
        Assert.False(atomicRefusal.Success);
        Assert.Null(await scope.ServiceProvider.GetRequiredService<FakeBlobStorage>().GetSizeAsync(blobPath));
        Assert.False(await db.PrimitiveTypes.AnyAsync(type => type.Id == unrelatedId));

        await fixture.ResetDatabaseAsync();
        var restored = await ImportManifestZipAsync(legacy, CreateBackup);
        Assert.True(restored.Success, string.Join("\n", restored.Warnings));
        Assert.Equal(disabled, (await db.EnumTypes.AsNoTracking().SingleAsync(type => type.Id == enumeration.Id)).Module);
        Assert.Equal(disabled, (await db.PrimitiveTypes.AsNoTracking().SingleAsync(type => type.Id == primitive.Id)).Module);

        BackupService CreateBackup(IServiceProvider services) =>
            ActivatorUtilities.CreateInstance<BackupService>(services, declarations);
    }

    [Fact]
    public async Task ManagedFieldTypes_EnumCodeCaseConflictLeavesExistingFileAndValuesIntact()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var spec = ManagedFieldTypeTests.Enumeration(level: SchemaEditLevel.Extendable);
        var declarations = new FieldTypeDeclarations([spec]);
        await FieldTypeProjector.ProjectAsync(db, [spec], default);
        var local = await db.EnumTypes.SingleAsync(type => type.Id == spec.Id);
        local.Update(local.Name, local.Code, local.Description,
            FieldTypePolicy.ValuesJson([.. spec.Values, new("custom", "Местная подпись")]));
        await db.SaveChangesAsync();

        var manifest = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var saved = Assert.Single(manifest.EnumTypes!, type => type.Id == spec.Id);
        var files = scope.ServiceProvider.GetRequiredService<FakeBlobStorage>();
        const string path = "assets/managed-enum-code-case.txt";
        await using var oldBytes = new MemoryStream([1, 2, 3]);
        await files.PutAsync(path, oldBytes, "text/plain");

        var refused = await RestoreAsync("CUSTOM");
        Assert.False(refused.Success);
        Assert.Contains(refused.Warnings, warning => warning.Contains(spec.Code));
        var refusedBytes = await ReadFileAsync();
        Assert.Equal<byte>([1, 2, 3], refusedBytes);
        var unchanged = await db.EnumTypes.AsNoTracking().SingleAsync(type => type.Id == spec.Id);
        Assert.Equal([.. spec.Values, new("custom", "Местная подпись")], FieldTypePolicy.Validate(unchanged, spec));

        var accepted = await RestoreAsync("custom");
        Assert.True(accepted.Success, string.Join("\n", accepted.Warnings));
        var acceptedBytes = await ReadFileAsync();
        Assert.Equal<byte>([4, 5], acceptedBytes);
        var restored = await db.EnumTypes.AsNoTracking().SingleAsync(type => type.Id == spec.Id);
        Assert.Equal([.. spec.Values, new("custom", "Местная подпись"), new("added", "Из копии")],
            FieldTypePolicy.Validate(restored, spec));

        Task<RestoreReport> RestoreAsync(string code)
        {
            using var values = FieldTypePolicy.ValuesJson([.. spec.Values, new(code, "Подпись из копии"), new("added", "Из копии")]);
            return ImportManifestZipAsync(manifest with { EnumTypes = [saved with { Values = values.RootElement.Clone() }] },
                services => ActivatorUtilities.CreateInstance<BackupService>(services, declarations), (path, [4, 5]));
        }

        async Task<byte[]> ReadFileAsync()
        {
            await using var stream = await files.DownloadAsync(path);
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            return bytes.ToArray();
        }
    }
}
