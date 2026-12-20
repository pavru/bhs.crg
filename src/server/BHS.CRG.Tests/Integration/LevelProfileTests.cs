using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

// AsTask: callbacks и проверки исключений требуют Task; ValueTask потребляется один раз.

/// <summary>Профиль уровня (issue #258): амбиентный инжект data.уровень.* + ленивое создание объекта.</summary>
[Collection("Integration")]
public class LevelProfileTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static JsonDocument J(string singleQuoted) => JsonDocument.Parse(singleQuoted.Replace('\'', '"'));
    private readonly Guid _userId = Guid.NewGuid();

    private async Task<(Guid ConstructionId, Guid SectionId, Guid SetId)> SetupAsync()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var c = await m.Send(new CreateConstructionCommand("Стройка", _userId));
        var s = await m.Send(new CreateSectionCommand(c.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(s.Id, "Комплект"));
        return (c.Id, s.Id, set.Id);
    }

    private async Task<Guid> CompositeTypeAsync(string name, string schema)
    {
        using var scope = fixture.Services.CreateScope();
        var dt = await scope.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new CreateDocumentTypeCommand(name, name, DocumentTypeKind.Composite, null, J(schema)));
        return dt.Id;
    }

    private async Task<Guid> CommonDataAsync(Guid typeId, string data, CatalogScope scope, Guid scopeId)
    {
        using var s = fixture.Services.CreateScope();
        var e = await s.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new CreateCommonDataEntryCommand("Профиль", typeId, J(data), scope, scopeId));
        return e.Id;
    }

    private async Task<GenerationContext> ResolveDocAsync(Guid setId, Guid docTypeId, string requisites)
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var inst = await m.Send(new AddDocumentToSetCommand(setId, docTypeId));
        await m.Send(new UpdateRequisitesCommand(inst.Id, J(requisites)));
        var full = await m.Send(new GetDocumentInstanceQuery(inst.Id));
        var resolver = scope.ServiceProvider.GetRequiredService<IEntityResolver>();
        return await resolver.ResolveAsync(DocumentView.From(full!));
    }

    [Fact]
    public async Task Profile_InjectedUnderУровеньKey_WithCascadeAndEmptyForUnset()
    {
        var (cId, _, setId) = await SetupAsync();
        var profType = await CompositeTypeAsync("Профиль стройки",
            "{'tags':['profile.construction'],'fields':[{'key':'Проект','title':'Проект','type':'string'}]}");
        await CommonDataAsync(profType, "{'Проект':'ЭОМ РД'}", CatalogScope.Construction, cId);

        var docType = await CompositeTypeAsync("АОСР", "{'fields':[]}");
        var ctx = await ResolveDocAsync(setId, docType, "{'Наименование':'Акт'}");

        var уровень = (JsonElement)ctx.Data["уровень"]!;
        // Стройка — заполнена данными профиля.
        Assert.Equal("ЭОМ РД", уровень.GetProperty("стройка").GetProperty("Проект").GetString());
        // Раздел/комплект — пустые объекты (профиль-типов нет), не отсутствие ключа.
        Assert.Equal(JsonValueKind.Object, уровень.GetProperty("раздел").ValueKind);
        Assert.Equal(JsonValueKind.Object, уровень.GetProperty("комплект").ValueKind);
        Assert.Empty(уровень.GetProperty("комплект").EnumerateObject());
    }

    [Fact]
    public async Task ProfileDiagnosticSurvivesEditingTheManualRequisite()
    {
        var (constructionId, _, setId) = await SetupAsync();
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник", "Источник", DocumentTypeKind.Document,
            null, J("{'fields':[{'key':'Метка','type':'string'}]}")));
        var docType = await m.Send(new CreateDocumentTypeCommand("Акт", "Акт", DocumentTypeKind.Document, null,
            J($$""" {'fields':[{'key':'Уровень','type':'doc-ref','typeId':'{{sourceType.Id}}'}]} """)));
        var profileType = await CompositeTypeAsync("Профиль стройки",
            $$""" {'tags':['profile.construction'],'fields':[{'key':'Ссылка','type':'doc-ref','typeId':'{{sourceType.Id}}'}]} """);

        var damaged = await m.Send(new AddDocumentToSetCommand(setId, sourceType.Id));
        await m.Send(new UpdateRequisitesCommand(damaged.Id, J("[]")));
        var healthy = await m.Send(new AddDocumentToSetCommand(setId, sourceType.Id));
        await m.Send(new UpdateRequisitesCommand(healthy.Id, J("{'Метка':'Исправно'}")));
        await CommonDataAsync(profileType,
            $$""" {'Ссылка':{'$ref':'document','instanceId':'{{damaged.Id}}','fieldKey':'Метка'} } """,
            CatalogScope.Construction, constructionId);
        var act = await m.Send(new AddDocumentToSetCommand(setId, docType.Id));
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var schemas = await builder.LoadSchemasAsync(default);

        foreach (var requisites in new[] { "{'Уровень':null}",
            $$""" {'Уровень':{'$ref':'document','instanceId':'{{healthy.Id}}','fieldKey':'Метка'} } """ })
        {
            await m.Send(new UpdateRequisitesCommand(act.Id, J(requisites)));
            var view = DocumentView.From((await m.Send(new GetDocumentInstanceQuery(act.Id)))!);
            var result = await builder.BuildAsync(view, TestAccess.All, schemas, default);

            var diagnostic = Assert.Single(result.Resolution, d => d.Code == "invalid-source-data");
            Assert.Equal("Уровень.стройка.Ссылка", diagnostic.Path);
            Assert.Equal(new ResolutionDiagnosticField("Уровень", true), diagnostic.Field);
        }
    }

    [Fact]
    public async Task OpeningLevelCatalog_LazilyCreatesProfileObject()
    {
        var (cId, _, _) = await SetupAsync();
        var profType = await CompositeTypeAsync("Профиль стройки", "{'tags':['profile.construction'],'fields':[]}");

        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var list = await m.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, CatalogScope.Construction, cId, null));

        Assert.Contains(list, o => o.CompositeTypeId == profType);
        var construction = await m.Send(new GetConstructionQuery(cId));
        Assert.NotNull(construction!.ProfileObjectId);
    }

    /// <summary>
    /// Назначение профилем — тот же выбор (issue #1185): запись профиль-типа, лежащая на уровне без
    /// связи и отправленная в архив, под профиль не берётся — иначе появился бы архивный профиль,
    /// которого действие «в архив» не допускает. Заводится новая, живая.
    /// </summary>
    [Fact]
    public async Task Под_профиль_уровня_архивная_запись_не_берётся()
    {
        var (cId, _, _) = await SetupAsync();
        var profType = await CompositeTypeAsync("Профиль стройки", "{'tags':['profile.construction'],'fields':[]}");
        var archived = await CommonDataAsync(profType, "{}", CatalogScope.Construction, cId);

        using var scope = fixture.Services.CreateScope();
        Assert.Equal(ArchiveOutcome.Changed,
            await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(archived, archived: true));
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        await m.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, CatalogScope.Construction, cId, null));

        var profile = (await m.Send(new GetConstructionQuery(cId)))!.ProfileObjectId;
        Assert.NotNull(profile);
        Assert.NotEqual(archived, profile);
    }

    [Fact]
    public async Task DeletingProfileType_IsBlocked()
    {
        var profType = await CompositeTypeAsync("Профиль стройки", "{'tags':['profile.construction'],'fields':[]}");
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var ex = await Assert.ThrowsAsync<ConflictException>(
            () => m.Send(new DeleteDocumentTypeCommand(profType)).AsTask());
        Assert.Contains("профиль", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeletingProfileObject_IsBlocked()
    {
        var (cId, _, _) = await SetupAsync();
        var profType = await CompositeTypeAsync("Профиль стройки", "{'tags':['profile.construction'],'fields':[]}");
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var list = await m.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, CatalogScope.Construction, cId, null)); // ensure
        var profileId = list.First(o => o.CompositeTypeId == profType).Id;

        var ex = await Assert.ThrowsAsync<ConflictException>(
            () => m.Send(new DeleteCommonDataEntryCommand(profileId)).AsTask());
        Assert.Contains("профиль", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
