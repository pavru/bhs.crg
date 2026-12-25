using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

public sealed partial class SystemCatalogDefinitionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FieldKeyMigrationChecksTheParentAfterWaitingForTheRecord(bool reparentWhileWaiting)
    {
        const string newKey = "ПеренесённыйКлюч";
        var root = await SeedCatalogAsync();
        var type = await SeedTypeAsync("MovableType", """{"fields":[{"key":"КлючВ1С","type":"string"}]}""");
        var record = await SeedRecordAsync(type, """{"КлючВ1С":"external-key"}""");
        using var scope = fixture.Services.CreateScope();
        var dataSets = scope.ServiceProvider.GetRequiredService<IDataSetService>();
        var file = await dataSets.UploadFileAsync(new UploadFileInput(
            Encoding.UTF8.GetBytes("A\nexternal-key\n"), "key.csv", "text/csv", "Тест", "System", null), default);
        var candidate = Assert.Single(await dataSets.DetectSourceCandidatesAsync(file.Id, TestAccess.All, default));
        var source = await dataSets.CreateSourceAsync(file.Id,
            new CreateSourceInput("Ключи", candidate.SheetOrPath, null), TestAccess.All, default);
        Assert.NotNull(await dataSets.CreateBindingAsync(new CreateBindingInput(record.Id, source.Id, CoreRecordTypes.OnecKey, null), default));
        await dataSets.CreateTemplateAsync(type.Id, new CreateTemplateInput("Ключ", CoreRecordTypes.OnecKey, null), default);

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var otherEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        var route = $"/api/document-types/{type.Id}";
        var rename = new { oldKey = CoreRecordTypes.OnecKey, newKey };
        using (var schema = await editor.PutAsJsonAsync(route + "/schema", new
        {
            schema = """{"fields":[{"key":"ПеренесённыйКлюч","type":"string"}]}""",
            fieldKeyRenames = new[] { rename },
        }))
            schema.EnsureSuccessStatusCode();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var locker = new NpgsqlConnection(IntegrationTestFixture.TestConnectionString);
        await locker.OpenAsync(deadline.Token);
        await using var tx = await locker.BeginTransactionAsync(deadline.Token);
        await using var lockRecord = new NpgsqlCommand(
            """SELECT "Id" FROM domain_objects WHERE "Id" = @id FOR NO KEY UPDATE""", locker, tx);
        lockRecord.Parameters.AddWithValue("id", record.Id);
        Assert.Equal(record.Id, await lockRecord.ExecuteScalarAsync(deadline.Token));
        var migration = editor.PostAsJsonAsync(route + "/migrate-field-key", rename, deadline.Token);

        await using var observer = new NpgsqlConnection(IntegrationTestFixture.TestConnectionString);
        await observer.OpenAsync(deadline.Token);
        await WaitForDefinitionOperationAsync(observer, "%FOR NO KEY UPDATE%", locker.ProcessID, deadline.Token);
        if (reparentWhileWaiting)
        {
            using var moved = await otherEditor.PutAsJsonAsync(route,
                new { type.Name, type.Code, parentId = root.Id }, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
            var view = await moved.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
            Assert.Contains(CoreRecordTypes.OnecKey, Keys(view, "protectedInheritedFieldKeys"));
        }
        await tx.CommitAsync(deadline.Token);

        using var result = await migration.WaitAsync(deadline.Token);
        Assert.Equal(reparentWhileWaiting ? HttpStatusCode.Conflict : HttpStatusCode.OK, result.StatusCode);
        if (!reparentWhileWaiting)
        {
            var counts = await result.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
            Assert.Equal(1, counts.GetProperty("migrated").GetInt32());
            Assert.Equal(1, counts.GetProperty("bindings").GetInt32());
            Assert.Equal(1, counts.GetProperty("templates").GetInt32());
        }

        var expected = reparentWhileWaiting ? CoreRecordTypes.OnecKey : newKey;
        var absent = reparentWhileWaiting ? newKey : CoreRecordTypes.OnecKey;
        var saved = await ReadRecordAsync(record.Id);
        Assert.Equal("external-key", saved.GetProperty(expected).GetString());
        Assert.False(saved.TryGetProperty(absent, out _));
        using var checkScope = fixture.Services.CreateScope();
        var savedDataSets = checkScope.ServiceProvider.GetRequiredService<IDataSetService>();
        Assert.Equal(expected, Assert.Single(await savedDataSets.ListBindingsAsync(record.Id, deadline.Token)).TargetFieldKey);
        Assert.Equal(expected, Assert.Single(await savedDataSets.ListTemplatesAsync(type.Id, deadline.Token)).TargetFieldKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReparentAndExclusionValidateInTheOrderTheyWrite(bool reparentFirst)
    {
        var root = await SeedCatalogAsync();
        var ordinary = await SeedTypeAsync("OrdinaryRoot", """{"fields":[{"key":"КлючВ1С","type":"string"}]}""");
        var parent = await SeedTypeAsync("MovableParent", EmptySchema, ordinary.Id);
        var child = await SeedTypeAsync("EditableChild", EmptySchema, parent.Id);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        using var otherEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var locker = new NpgsqlConnection(IntegrationTestFixture.TestConnectionString);
        await locker.OpenAsync(deadline.Token);
        await using var tx = await locker.BeginTransactionAsync(deadline.Token);
        await using var lockRow = new NpgsqlCommand(
            """SELECT "Id" FROM document_types WHERE "Id" = @id FOR NO KEY UPDATE""", locker, tx);
        lockRow.Parameters.AddWithValue("id", reparentFirst ? parent.Id : child.Id);
        await lockRow.ExecuteScalarAsync(deadline.Token);

        Task<HttpResponseMessage> Move() => editor.PutAsJsonAsync($"/api/document-types/{parent.Id}",
            new { parent.Name, parent.Code, parentId = root.Id }, deadline.Token);
        Task<HttpResponseMessage> Exclude() => otherEditor.PutAsJsonAsync($"/api/document-types/{child.Id}/schema",
            new { schema = LegacyExclusion }, deadline.Token);

        await using var observer = new NpgsqlConnection(IntegrationTestFixture.TestConnectionString);
        await observer.OpenAsync(deadline.Token);
        var first = reparentFirst ? Move() : Exclude();
        await WaitForDefinitionOperationAsync(observer, "%UPDATE document_types%", locker.ProcessID, deadline.Token);
        var second = reparentFirst ? Exclude() : Move();
        await WaitForDefinitionOperationAsync(observer, "%LOCK TABLE document_types IN SHARE ROW EXCLUSIVE MODE%", 0, deadline.Token);
        await tx.CommitAsync(deadline.Token);

        using var written = await first.WaitAsync(deadline.Token);
        using var refused = await second.WaitAsync(deadline.Token);
        Assert.Equal(HttpStatusCode.OK, written.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var error = await refused.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
        Assert.Contains(CoreRecordTypes.OnecKey, error.GetProperty("error").GetString());

        using var scope = fixture.Services.CreateScope();
        var byId = (await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync(deadline.Token))
            .ToDictionary(type => type.Id);
        Assert.Equal(reparentFirst ? root.Id : ordinary.Id, byId[parent.Id].ParentId);
        var inherited = DocumentTypeSchemaReader.Field(child.Id, CoreRecordTypes.OnecKey, byId);
        if (reparentFirst) Assert.True(inherited?.Locked);
        else Assert.Null(inherited);
    }

    private static async Task WaitForDefinitionOperationAsync(NpgsqlConnection observer, string query, int blocker, CancellationToken ct)
    {
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock'
                    AND query LIKE @pattern AND (@blocker = 0 OR @blocker = ANY(pg_blocking_pids(pid))))
            """, observer);
        waiting.Parameters.AddWithValue("pattern", query);
        waiting.Parameters.AddWithValue("blocker", blocker);
        while (!((bool)(await waiting.ExecuteScalarAsync(ct))!)) await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
    }
}
