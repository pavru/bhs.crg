using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class UnitCatalogWriteTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(32, false)]
    [InlineData(1, true)]
    [InlineData(32, true)]
    public async Task CommonWritesRequireAStableUnitFamily(int depth, bool moveAncestor)
    {
        await fixture.ResetDatabaseAsync();
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var root = Type(CoreRecordTypes.UnitCode);
        var parent = root;
        for (var level = 1; level < depth; level++)
        {
            parent = Type($"UnitAncestor{level}", parent.Id);
            db.Add(parent);
        }
        var changing = Type("ChangingUnitFamily");
        var cardType = moveAncestor ? Type("NestedCardType", changing.Id) : changing;
        if (moveAncestor) db.Add(cardType);
        var live = Card(cardType.Id);
        var archived = Card(cardType.Id);
        db.AddRange(root, changing, live, archived);
        await db.SaveChangesAsync();
        var archive = scope.ServiceProvider.GetRequiredService<IRecordArchive>();
        Assert.Equal(ArchiveOutcome.Changed, await archive.SetAsync(archived.Id, true));

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        // Режим блокировки назначения при continue-source. Запрос записи освобождает свою строку,
        // чтобы не ждать таблицу карточек, удерживая одновременно определения.
        await using (var restoring = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync("LOCK TABLE domain_objects IN SHARE ROW EXCLUSIVE MODE", ct);
            await AssertWritesAsync(HttpStatusCode.Conflict);
            await restoring.RollbackAsync(ct);
        }

        await using (var definition = await db.Database.BeginTransactionAsync(ct))
        {
            await mediator.Send(new UpdateDocumentTypeCommand(changing.Id, changing.Name, changing.Code, parent.Id), ct);
            await AssertWritesAsync(HttpStatusCode.Conflict);
            await definition.CommitAsync(ct);
        }

        await AssertWritesAsync(HttpStatusCode.Forbidden);
        var unchanged = await db.DomainObjects.AsNoTracking().Where(row => row.CompositeTypeId == cardType.Id)
            .ToDictionaryAsync(row => row.Id, ct);
        Assert.Equal(2, unchanged.Count);
        Assert.Equal(live.DisplayName, unchanged[live.Id].DisplayName);
        Assert.Null(unchanged[live.Id].ArchivedAt);
        Assert.NotNull(unchanged[archived.Id].ArchivedAt);

        using var allowed = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        using var created = await CreateAsync(allowed, cardType.Id);
        created.EnsureSuccessStatusCode();
        using var updated = await UpdateAsync(allowed, live.Id);
        updated.EnsureSuccessStatusCode();

        async Task AssertWritesAsync(HttpStatusCode expected)
        {
            using var create = await editor.PostAsJsonAsync(Common, new
            {
                displayName = "Параллельная карточка", compositeTypeId = cardType.Id, scope = "System", data = "{}",
            }, ct);
            Assert.Equal(expected, create.StatusCode);

            var current = await editor.GetFromJsonAsync<JsonElement>($"{Common}/{live.Id}", ct);
            using var update = new HttpRequestMessage(HttpMethod.Put, $"{Common}/{live.Id}")
            {
                Content = JsonContent.Create(new { displayName = "Параллельная правка", data = "{}" }),
            };
            update.Headers.TryAddWithoutValidation("If-Match", current.GetProperty("version").GetString());
            using var changed = await editor.SendAsync(update, ct);
            Assert.Equal(expected, changed.StatusCode);
            using var archivedNow = await editor.PostAsync($"{Common}/{live.Id}/archive", null, ct);
            Assert.Equal(expected, archivedNow.StatusCode);
            using var restored = await editor.PostAsync($"{Common}/{archived.Id}/unarchive", null, ct);
            Assert.Equal(expected, restored.StatusCode);
            using var deleted = await editor.DeleteAsync($"{Common}/{live.Id}", ct);
            Assert.Equal(expected, deleted.StatusCode);
        }
    }
}
