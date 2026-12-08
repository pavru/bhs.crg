using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Tests.Integration;

public partial class MigrationCensusTests
{
    [Fact]
    public async Task ManagedFieldTypes_UpgradeKeepsStoredOptionsAndReferences()
    {
        await using var db = await CreateDatabaseAsync("managed_fields");
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, name => name.EndsWith("_ManageFieldTypeDefinitions", StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        Assert.True(index > 0);
        await migrator.MigrateAsync(migrations[index - 1]);

        var ordinaryId = Guid.NewGuid();
        using var values = ClassificationTrees.OptionsJson([.. ClassificationTrees.SystemOptions, new("Equipment", "Оборудование")]);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO enum_types ("Id", "Name", "Code", "Values", "CreatedAt", "UpdatedAt")
            VALUES ({ClassificationTrees.EnumId}, {ClassificationTrees.EnumName}, {ClassificationTrees.EnumCode},
                {values.RootElement.GetRawText()}::jsonb, now(), now())
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO primitive_types ("Id", "Name", "Code", "BaseType", "Constraints", "CreatedAt", "UpdatedAt")
            VALUES ({ordinaryId}, 'Инвентарный код', 'inventory', 'string', jsonb_build_object(), now(), now())
            """);
        var type = DocumentType.Create("Оборудование", "Equipment", DocumentTypeKind.Composite, null,
            ModuleTypeProjectionHandler.ClassificationSchema(), TypeOwner.Core, TypeVisibility.Shared);
        db.DocumentTypes.Add(type);
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();
        await ClassificationTreeEnum.ProjectAsync(db, default);
        await ClassificationTreeEnum.ProjectAsync(db, default);

        var tree = await db.EnumTypes.AsNoTracking().SingleAsync();
        Assert.Equal(ClassificationTrees.EnumId, tree.Id);
        Assert.True(tree.IsSystemManaged);
        Assert.Equal(SchemaEditLevel.Extendable, tree.EditLevel);
        Assert.Contains(new ClassificationTrees.Option("Equipment", "Оборудование"), ClassificationTrees.ReadOptions(tree.Values));
        Assert.Equal([ClassificationTrees.Nomenclature, ClassificationTrees.WorkType], tree.ProtectedValueCodes);
        Assert.Equal(ClassificationTrees.EnumId, DocumentTypeSchemaReader.EffectiveFields(type.Id, new Dictionary<Guid, DocumentType>
        {
            [type.Id] = await db.DocumentTypes.AsNoTracking().SingleAsync(row => row.Id == type.Id),
        }).Single(field => field.Key == ClassificationTrees.TreeKey).TypeId);

        var ordinary = await db.PrimitiveTypes.AsNoTracking().SingleAsync();
        Assert.Equal(ordinaryId, ordinary.Id);
        Assert.False(ordinary.IsSystemManaged);
        Assert.Equal(SchemaEditLevel.Open, ordinary.EditLevel);
    }
}
