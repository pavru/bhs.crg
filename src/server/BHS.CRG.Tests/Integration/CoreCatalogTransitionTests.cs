using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed partial class CoreCatalogTransitionTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string WorkUrl = "/api/document-types/core-catalog-transition/work-types";
    private const string NomenclatureUrl = "/api/document-types/core-catalog-transition/nomenclature";
    private const string NomenclatureCreate = "core.nomenclature.edit";
    private const string UnitField = "Единица";
    private const string UnitSchema = """{"fields":[{"key":"Единица","type":"string"}]}""";
    private const string Missing = "компл.";
    private readonly WorkTypeSeed seed = new(fixture);

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PreviewGroupsTextUnitsFromTheWholeFamilyAndChangesVersionWithItsInputs()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var pieces = await AddRawAsync(units.Id, "штука", "{}", aliases: ["шт."]);
        var pack = await AddRawAsync(units.Id, "уп.");
        var box = await AddRawAsync(units.Id, "упаковка", "{}", aliases: ["уп."]);
        var archivedUnit = await AddRawAsync(units.Id, Missing);
        await seed.ArchiveAsync(archivedUnit.Id);
        var type = await seed.TypeAsync("OldNomenclature", "Материалы",
            """{"tags":["role.nomenclature"],"fields":[{"key":"Единица","type":"string"}]}""");
        var child = await seed.TypeAsync("ChildMaterials", "Подтип", parentId: type.Id);
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Вложенные виды работ", UnitSchema, type.Id);
        var ownDoor = await AddRawAsync(work.Id, "Другой справочник", Data("чужая единица"));
        var first = await AddRawAsync(type.Id, "Первая", Data("шт."));
        var second = await AddRawAsync(child.Id, "Вторая", Data("шт."));
        var archived = await AddRawAsync(child.Id, "Архивная", Data("уп."));
        await seed.ArchiveAsync(archived.Id);
        var missing = await AddRawAsync(child.Id, "Без кандидата", Data(Missing));
        var reference = await AddRawAsync(type.Id, "Сохранённая ссылка",
            JsonSerializer.Serialize(new Dictionary<string, object> { [UnitField] = WorkTypeSeed.Ref(pieces) }));

        using var http = await SignedInAsync(CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        var before = await StoredAsync(type.Id);
        var proposal = (await http.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        Assert.Equal(type.Id, proposal.RootId);
        Assert.True(proposal.CanSelectUnits);
        Assert.Contains("текстовые единицы", proposal.Reason);
        Assert.Equal(2, proposal.Schemas.Count);
        Assert.Equal(3, proposal.Groups.Count);
        var unique = Assert.Single(proposal.Groups, group => group.State == "unique");
        Assert.Equal(pieces.Id, Assert.Single(unique.Candidates).Id);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), unique.Cards.Select(row => row.Id).Order());
        Assert.All(unique.Cards, row => Assert.Equal(UnitField, row.Field));
        var ambiguous = Assert.Single(proposal.Groups, group => group.State == "ambiguous");
        Assert.Equal(new[] { pack.Id, box.Id }.Order(), ambiguous.Candidates.Select(row => row.Id).Order());
        Assert.Equal(archived.Id, Assert.Single(ambiguous.Cards).Id);
        Assert.True(Assert.Single(ambiguous.Cards).Archived);
        var absent = Assert.Single(proposal.Groups, group => group.State == "missing");
        Assert.Empty(absent.Candidates);
        Assert.Equal(missing.Id, Assert.Single(absent.Cards).Id);
        Assert.DoesNotContain(proposal.Groups.SelectMany(group => group.Cards), row => row.Id == reference.Id);
        Assert.DoesNotContain(proposal.Groups.SelectMany(group => group.Cards), row => row.Id == ownDoor.Id);
        Assert.Equal(proposal.Version, (await http.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!.Version);
        Assert.Equal(before, await StoredAsync(type.Id));

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.DomainObjects.SingleAsync(row => row.Id == archived.Id);
            row.SetData(JsonDocument.Parse(Data(Missing)));
            await db.SaveChangesAsync();
        }
        var changed = (await http.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        Assert.NotEqual(proposal.Version, changed.Version);
        Assert.Contains(Assert.Single(changed.Groups, group => group.Value == Missing).Cards, row => row.Id == archived.Id);
        var added = await AddRawAsync(child.Id, "Новая", Data("новая ед."));
        var extended = (await http.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        Assert.NotEqual(changed.Version, extended.Version);
        Assert.Contains(extended.Groups.SelectMany(group => group.Cards), row => row.Id == added.Id);
        await AddRawAsync(units.Id, Missing);
        var withCandidate = (await http.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        Assert.NotEqual(extended.Version, withCandidate.Version);
        Assert.Equal("unique", Assert.Single(withCandidate.Groups, group => group.Value == Missing).State);
    }

    [Fact]
    public async Task PreviewNeedsOperationAndSubjectRightsAndOmitsClosedDetailsWithModuleDisabled()
    {
        var root = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ", UnitSchema);
        var work = await AddRawAsync(root.Id, "Доступная", Data("шт."));
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var unit = await AddRawAsync(units.Id, "Штука вне прав", aliases: ["шт."]);

        var registry = fixture.Services.GetRequiredService<ModuleRegistry>();
        var disabled = registry.Disabled[0].Code;
        var closed = DocumentType.Create("Закрытая схема", "PrivateWork", DocumentTypeKind.Composite, root.Id,
            JsonDocument.Parse(UnitSchema), disabled, TypeVisibility.Closed);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(closed);
            await db.SaveChangesAsync();
        }
        var hidden = await AddRawAsync(closed.Id, "Закрытая карточка", Data("секретная единица"));

        using var anonymous = fixture.CreateClient();
        using var unauthorized = await anonymous.GetAsync(WorkUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var catalogReader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.TypesEdit);
        using var forbidden = await catalogReader.GetAsync(WorkUrl);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var editor = await SignedInAsync(CorePermissions.WorkTypesEdit);
        using var crossSubject = await editor.GetAsync(NomenclatureUrl);
        Assert.Equal(HttpStatusCode.Forbidden, crossSubject.StatusCode);
        using var response = await editor.GetAsync(WorkUrl);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        foreach (var detail in new[] { closed.Id.ToString(), hidden.Id.ToString(), closed.Name,
                     hidden.DisplayName!, unit.Id.ToString(), unit.DisplayName! })
            Assert.DoesNotContain(detail, json, StringComparison.OrdinalIgnoreCase);
        var result = (await response.Content.ReadFromJsonAsync<CoreCatalogTransition>())!;
        Assert.StartsWith("Доступна только часть семейства.", result.Reason);
        Assert.Equal(root.Id, Assert.Single(result.Schemas).Id);
        Assert.False(result.CanSelectUnits);
        var group = Assert.Single(result.Groups);
        Assert.Empty(group.Candidates);
        Assert.Equal("unavailable", group.State);
        Assert.Equal(work.Id, Assert.Single(group.Cards).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewReadsSharedLegacyCatalogsWithoutIdRights(bool idEnabled)
    {
        await using var disabledHost = idEnabled ? null : new TransitionWithoutIdHost();
        var host = (IntegrationTestFixture?)disabledHost ?? fixture;
        if (disabledHost is not null) await disabledHost.ResetDatabaseAsync();
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        Assert.Equal(idEnabled, host.Services.GetRequiredService<ModuleRegistry>().IsEnabled("id"));

        var legacySeed = new WorkTypeSeed(host);
        var root = await legacySeed.SendAsync(new CreateDocumentTypeCommand("Прежние виды работ", CoreRecordTypes.WorkTypeCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse(UnitSchema), "id"));
        var work = await AddRawAsync(root.Id, "Вид работы", Data("шт."), host: host);
        var units = await legacySeed.SendAsync(new CreateDocumentTypeCommand("Прежние единицы", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse("""{"fields":[]}"""), "id"));
        var unitSubtype = await legacySeed.SendAsync(new CreateDocumentTypeCommand("Прежний подтип единиц",
            "PreviousUnitSubtype", DocumentTypeKind.Composite, units.Id, JsonDocument.Parse("""{"fields":[]}"""), "id"));
        var unit = await AddRawAsync(unitSubtype.Id, "шт.", host: host);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(DocumentType.Create("Закрытый подтип ИД", "ClosedIdWork", DocumentTypeKind.Composite,
                root.Id, JsonDocument.Parse(UnitSchema), "id", TypeVisibility.Closed));
            await db.SaveChangesAsync();
        }

        var preview = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(root.Id, preview.RootId);
        Assert.Equal(root.Id, Assert.Single(preview.Schemas).Id);
        Assert.StartsWith("Доступна только часть семейства.", preview.Reason);
        Assert.True(preview.CanSelectUnits);
        var group = Assert.Single(preview.Groups);
        Assert.Equal(work.Id, Assert.Single(group.Cards).Id);
        Assert.Equal(unit.Id, Assert.Single(group.Candidates).Id);

        using var saved = await SaveDecision(editor, preview.Version, Guid.NewGuid(), ("шт.", unit.Id));
        saved.EnsureSuccessStatusCode();
        var reopened = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(new TransitionDecision(work.Id, UnitField, "шт.", unit.Id), Assert.Single(reopened.Decisions));
    }

    private sealed class TransitionWithoutIdHost : ModuleOnlyHost
    {
        protected override string ModuleCode => "work";
        protected override string DatabaseSuffix => "transition_no_id";
    }

    [Theory]
    [InlineData(TypeOwner.Core)]
    [InlineData("id")]
    public async Task PreviewSelectsUnitsFromTheirOwnFamilyAndRequiresCatalogEdit(string workOwner)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var workCode = workOwner == "id" ? CoreRecordTypes.WorkTypeCode.ToLowerInvariant() : CoreRecordTypes.WorkTypeCode;
        var work = await seed.SendAsync(new CreateDocumentTypeCommand("Вложенные виды работ", workCode,
            DocumentTypeKind.Composite, units.Id, JsonDocument.Parse("""{"fields":[]}"""), workOwner));
        if (workOwner == "id") await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Восстановленный точный корень видов работ");
        await AddRawAsync(work.Id, "Кабельная работа", aliases: ["шт."]);
        var material = await seed.TypeAsync("OldMaterial", "Материал",
            """{"tags":["role.nomenclature"],"fields":[{"key":"Единица","type":"string"}]}""");
        await AddRawAsync(material.Id, "Кабель", Data("шт."));

        using var creator = await SignedInAsync(NomenclatureCreate, CorePermissions.UnitsEdit);
        using var denied = await creator.GetAsync(NomenclatureUrl);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var editor = await SignedInAsync(CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        using var crossSubject = await editor.GetAsync(WorkUrl);
        Assert.Equal(HttpStatusCode.Forbidden, crossSubject.StatusCode);
        var before = (await editor.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        var missing = Assert.Single(before.Groups);
        Assert.Equal("missing", missing.State);
        Assert.Empty(missing.Candidates);

        var actualSubtype = await seed.TypeAsync("UnitSubtype", "Подтип единиц", parentId: units.Id);
        var actual = await AddRawAsync(actualSubtype.Id, "Штука", aliases: ["шт."]);
        var after = (await editor.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        var matched = Assert.Single(after.Groups);
        Assert.Equal("unique", matched.State);
        Assert.Equal(actual.Id, Assert.Single(matched.Candidates).Id);
    }

    [Fact]
    public async Task PreviewDoesNotTreatReferenceToNestedWorkTypeAsASecondUnitField()
    {
        const string empty = """{"fields":[]}""";
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы измерения");
        var work = await seed.SendAsync(new CreateDocumentTypeCommand("Виды работ", CoreRecordTypes.WorkTypeCode,
            DocumentTypeKind.Composite, units.Id, JsonDocument.Parse(empty)));
        var material = await seed.SendAsync(new CreateDocumentTypeCommand("Номенклатура", CoreRecordTypes.NomenclatureCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""
                {"tags":["role.nomenclature"],"fields":[
                    {"key":"ЕдиницаИзмерения","type":"string","tags":["nomenclature.unit"]},
                    {"key":"РаботаПрименения","type":"complex","typeId":"{{work.Id}}"}
                ]}
                """)));
        var unit = await seed.RecordAsync(units.Id, "шт.");
        var workRow = await seed.RecordAsync(work.Id, "Кабельная работа");
        var materialRow = await seed.RecordAsync(material.Id, "Кабель", JsonSerializer.Serialize(
            new Dictionary<string, object>
            {
                [CoreRecordTypes.UnitCode] = "шт.",
                ["РаботаПрименения"] = WorkTypeSeed.Ref(workRow),
            }));

        using var editor = await SignedInAsync(CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        var preview = (await editor.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        var group = Assert.Single(preview.Groups);
        var card = Assert.Single(group.Cards);
        Assert.Equal(materialRow.Id, card.Id);
        Assert.Equal(CoreRecordTypes.UnitCode, card.Field);
        Assert.Equal("unique", group.State);
        Assert.Equal(unit.Id, Assert.Single(group.Candidates).Id);
        Assert.Contains("хранит текстовые единицы", preview.Reason);
    }

    [Theory]
    [InlineData(TypeOwner.Core, false, "exact")]
    [InlineData(TypeOwner.Core, true, "exact")]
    [InlineData("id", false, "exact")]
    [InlineData("id", true, "exact")]
    [InlineData(TypeOwner.Core, false, "ambiguous")]
    [InlineData(TypeOwner.Core, true, "ambiguous")]
    [InlineData("id", false, "ambiguous")]
    [InlineData("id", true, "ambiguous")]
    [InlineData(TypeOwner.Core, false, "closed-exact")]
    [InlineData(TypeOwner.Core, true, "closed-exact")]
    [InlineData("id", false, "closed-exact")]
    [InlineData("id", true, "closed-exact")]
    public async Task PreviewAcceptsSavedUnitTargetFromCompatibleHistoricalRoot(string owner, bool useSubtype, string unitRoot)
    {
        const string empty = """{"fields":[]}""";
        var legacy = await seed.SendAsync(new CreateDocumentTypeCommand("Прежние единицы",
            CoreRecordTypes.UnitCode.ToLowerInvariant(), DocumentTypeKind.Composite, null, JsonDocument.Parse(empty), owner));
        var target = useSubtype
            ? await seed.SendAsync(new CreateDocumentTypeCommand("Прежний подтип единиц", "LegacyUnitsSubtype",
                DocumentTypeKind.Composite, legacy.Id, JsonDocument.Parse(empty), owner))
            : legacy;
        var unit = await seed.RecordAsync(target.Id, "шт.");
        var material = await seed.SendAsync(new CreateDocumentTypeCommand("Номенклатура", CoreRecordTypes.NomenclatureCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""
                {"tags":["role.nomenclature"],"fields":[
                    {"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{target.Id}}","tags":["nomenclature.unit"]}
                ]}
                """), owner));
        await seed.RecordAsync(material.Id, "Кабель", JsonSerializer.Serialize(
            new Dictionary<string, object> { [CoreRecordTypes.UnitCode] = WorkTypeSeed.Ref(unit) }));
        if (unitRoot == "closed-exact")
        {
            using var scope = fixture.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(DocumentType.Create("Закрытые единицы", CoreRecordTypes.UnitCode,
                DocumentTypeKind.Composite, null, JsonDocument.Parse(empty), TypeOwner.Core, TypeVisibility.Closed));
            await db.SaveChangesAsync();
        }
        else
            await seed.TypeAsync(unitRoot == "exact" ? CoreRecordTypes.UnitCode : CoreRecordTypes.UnitCode.ToUpperInvariant(),
                "Восстановленные единицы");
        var before = await StoredAsync(material.Id);

        using var editor = await SignedInAsync(CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        var preview = (await editor.GetFromJsonAsync<CoreCatalogTransition>(NomenclatureUrl))!;
        Assert.Equal(material.Id, preview.RootId);
        Assert.Equal(unitRoot == "exact", preview.CanSelectUnits);
        if (owner == TypeOwner.Core)
            Assert.Null(preview.Reason);
        else
            Assert.Contains($"тип «{target.Name}» — принадлежит модулю «id»", preview.Reason);
        Assert.Empty(preview.Groups);
        Assert.Equal(before, await StoredAsync(material.Id));
    }

    [Fact]
    public async Task PreviewExplainsIncompleteFamilyEvenWhenVisibleRowsNeedNoDecision()
    {
        var (_, work) = await seed.ClassifierAsync();
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hidden = DocumentType.Create("Закрытый подтип", "HiddenWork", DocumentTypeKind.Composite, work.Id,
                JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Closed);
            db.DocumentTypes.Add(hidden);
            await db.SaveChangesAsync();
        }
        using var editor = await SignedInAsync(CorePermissions.WorkTypesEdit);
        var preview = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(work.Id, Assert.Single(preview.Schemas).Id);
        Assert.Empty(preview.Groups);
        Assert.StartsWith("Доступна только часть семейства.", preview.Reason);
    }

    [Fact]
    public async Task ProposalAndVersionShareASnapshotWhenARowAndSchemaChangeDuringTheRead()
    {
        var root = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ", UnitSchema);
        var row = await AddRawAsync(root.Id, "Карточка", Data("до изменения"));
        var probe = new AfterSchemaRead();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit);
        var original = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        probe.Write = async ct =>
        {
            using var scope = fixture.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var schema = await db.DocumentTypes.SingleAsync(type => type.Id == root.Id, ct);
            schema.UpdateSchema(JsonDocument.Parse("""{"fields":[{"key":"Ед","type":"string"}]}"""));
            var item = await db.DomainObjects.SingleAsync(item => item.Id == row.Id, ct);
            item.SetData(JsonDocument.Parse("""{"Ед":"после изменения"}"""));
            await db.SaveChangesAsync(ct);
        };
        var concurrent = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Null(probe.Write);
        Assert.Equal(original.Version, concurrent.Version);
        Assert.Equal("до изменения", Assert.Single(concurrent.Groups).Value);
        var refreshed = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.NotEqual(original.Version, refreshed.Version);
        Assert.NotEqual(Assert.Single(original.Schemas).Version, Assert.Single(refreshed.Schemas).Version);
        Assert.Equal("после изменения", Assert.Single(refreshed.Groups).Value);
    }

    private sealed class AfterSchemaRead : DbCommandInterceptor
    {
        public Func<CancellationToken, Task>? Write { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Write is { } write && command.CommandText.Contains("FROM document_types", StringComparison.Ordinal))
            {
                Write = null;
                await write(cancellationToken);
            }
            return result;
        }
    }

    private Task<HttpClient> SignedInAsync(params string[] subject) =>
        GrantedSignIn.WithPermissionsAsync(fixture, [CorePermissions.TypesEdit, CorePermissions.CatalogRead, .. subject]);

    private static string Data(string text) => JsonSerializer.Serialize(new Dictionary<string, string> { [UnitField] = text });

    private async Task<DomainObject> AddRawAsync(Guid typeId, string name, string data = "{}",
        string[]? aliases = null, IntegrationTestFixture? host = null)
    {
        using var scope = (host ?? fixture).Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = DomainObject.Create(typeId, name, JsonDocument.Parse(data), CatalogScope.System, null, aliases);
        db.DomainObjects.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private async Task<string[]> StoredAsync(Guid typeId)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var type = await db.DocumentTypes.SingleAsync(type => type.Id == typeId);
        var rows = await db.DomainObjects.OrderBy(row => row.Id).ToArrayAsync();
        return [type.Schema.RootElement.GetRawText(), type.UpdatedAt.ToString("O"),
            .. rows.Select(row => $"{row.Id}:{row.Version}:{row.IsArchived}:{row.Data.RootElement.GetRawText()}")];
    }
}
