using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Import;
using BHS.CRG.Modules.Plan.Matching;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Plan;

[Collection(PlanOnlyCollection.Name)]
public class MaterialIdentityTests(PlanOnlyHost host)
{
    [Fact]
    public async Task Самостоятельный_материал_и_ресурс_объединяются_по_паре_без_обоснования()
    {
        var c = await EstimateSeed.ClassifierAsync(host);
        var site = await EstimateSeed.SiteAsync(host);
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var name = $"Профиль {Guid.NewGuid():N}";
        var work = new EstimateRowDraft("Монтаж", Materials: [new(name, 2m, "код 1", "шт"), new(name, 5m, "код 3", "1000 шт")]);
        var material = new EstimateRowDraft(name, Kind: EstimateRowKind.Material,
            Materials: [new(name.ToUpperInvariant(), 3m, "код 2", " ШТ ")]);
        var revision = (await EstimateSeed.RevisionAsync(host, estimate, work, material)).Id;
        var editor = await EstimateImportFlow.EditorAsync(host);
        var address = $"/api/plan/revisions/{revision}/materials";
        var groups = (await editor.GetFromJsonAsync<JsonElement>(address)).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, groups.Length);
        var group = Assert.Single(groups, g => g.GetProperty("rows").GetInt32() == 2);
        Assert.Equal(5m, group.GetProperty("quantity").GetDecimal());
        Assert.Equal(["код 1", "код 2"], group.GetProperty("sourceCodes").EnumerateArray().Select(c => c.GetString()));
        Assert.True(group.GetProperty("canRemember").GetBoolean());
        var resource = group.GetProperty("resourceId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync($"/api/plan/revisions/{revision}/resources/{resource}/candidates")).StatusCode);

        var version = await RateMatchFlow.VersionAsync(editor, estimate, revision);
        var old = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new[] { "код 1", name, "шт" }));
        HttpRequestMessage Match(string key) => RateMatchFlow.With(HttpMethod.Put, address + "/match", version,
            new { key, nomenclatureId = c.Nomenclature, remember = true });
        var refused = await editor.SendAsync(Match(old));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("перечитайте", await refused.Content.ReadAsStringAsync());
        var refreshed = (await editor.GetFromJsonAsync<JsonElement>(address)).GetProperty("items").EnumerateArray()
            .Single(g => g.GetProperty("rows").GetInt32() == 2);
        var applied = await editor.SendAsync(Match(refreshed.GetProperty("key").GetString()!));
        Assert.True(applied.IsSuccessStatusCode, await applied.Content.ReadAsStringAsync());
        Assert.Equal(2, (await applied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("matched").GetInt32());

        var stored = await RateMatchFlow.RowsAsync(editor, revision);
        var materials = stored.SelectMany(r => r.GetProperty("materials").EnumerateArray()).ToArray();
        Assert.Equal(2, materials.Count(m => m.GetProperty("nomenclatureId").ValueKind == JsonValueKind.String));
        Assert.Null(materials.Single(m => m.GetProperty("sourceCode").GetString() == "код 3").GetProperty("nomenclatureId").GetString());

        using var scope = host.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IEstimateRowMatcher>().ApplyAsync(
            new EstimateRowMatchTarget(Guid.NewGuid(), null),
            [new("Работа", Materials: [new(name, 1m, "код 4", "шт")]),
             new("Материал", Kind: EstimateRowKind.Material, Materials: [new(name, 1m, "код 5", "шт")])], CancellationToken.None);
        Assert.All(rows, row => Assert.Equal(c.Nomenclature, Assert.Single(row.Materials!).NomenclatureId));
    }

    [Fact]
    public async Task Неполные_пары_сопоставляются_по_вхождению_и_разный_масштаб_не_сливается()
    {
        var seed = new ResourceMatchingTests(host);
        var target = await seed.NomenclatureAsync($"Позиция {Guid.NewGuid():N}");
        var (estimate, revision, _) = await seed.RevisionAsync(
            new EstimateMaterialDraft("", 1m, "код 1", "шт"),
            new EstimateMaterialDraft("", 2m, "код 2", "шт"),
            new EstimateMaterialDraft("Модуль", 3m, "код 3"),
            new EstimateMaterialDraft("Модуль", 4m, "код 4"),
            new EstimateMaterialDraft("Источник", 5m, "код 5", "мВт"),
            new EstimateMaterialDraft("Источник", 6m, "код 6", "МВт"));
        var editor = await EstimateImportFlow.EditorAsync(host);
        var address = $"/api/plan/revisions/{revision}/materials";
        var list = await editor.GetFromJsonAsync<JsonElement>(address);
        var groups = list.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(6, groups.Length);
        Assert.Equal(6, groups.Select(g => g.GetProperty("key").GetString()).Distinct().Count());
        Assert.All(groups.Take(4), g => Assert.False(g.GetProperty("canRemember").GetBoolean()));
        var firstKey = groups[0].GetProperty("key").GetString();
        var version = await RateMatchFlow.VersionAsync(editor, estimate, revision);
        var response = await editor.SendAsync(RateMatchFlow.With(HttpMethod.Put, address + "/match", version,
            new { key = firstKey, nomenclatureId = target, remember = true }));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, result.GetProperty("matched").GetInt32());
        Assert.Equal(0, result.GetProperty("memory").GetProperty("remembered").GetInt32());
        var row = Assert.Single(await RateMatchFlow.RowsAsync(editor, revision));
        var materials = row.GetProperty("materials").EnumerateArray().ToArray();
        Assert.Equal(target, materials[0].GetProperty("nomenclatureId").GetGuid());
        Assert.All(materials.Skip(1), m => Assert.Equal(JsonValueKind.Null, m.GetProperty("nomenclatureId").ValueKind));
    }

    [Fact]
    public async Task Очередь_сопоставляет_только_пропуски_а_полная_замена_всегда_явна()
    {
        var seed = new ResourceMatchingTests(host);
        var first = await seed.NomenclatureAsync($"Первая {Guid.NewGuid():N}");
        var second = await seed.NomenclatureAsync($"Вторая {Guid.NewGuid():N}");
        var name = $"Материал {Guid.NewGuid():N}";
        var (estimate, revision, _) = await seed.RevisionAsync(
            new EstimateMaterialDraft(name, 1m, "код 1", "шт", first),
            new EstimateMaterialDraft(name, 2m, "код 2", "шт"));
        var editor = await EstimateImportFlow.EditorAsync(host);
        var address = $"/api/plan/revisions/{revision}/materials";
        var group = Assert.Single((await editor.GetFromJsonAsync<JsonElement>(address)).GetProperty("items").EnumerateArray());
        var key = group.GetProperty("key").GetString();
        var version = await RateMatchFlow.VersionAsync(editor, estimate, revision);
        Assert.Equal(1, group.GetProperty("unmatchedRows").GetInt32());

        HttpRequestMessage Match(Guid target, bool onlyUnmatched, bool remember = true) =>
            RateMatchFlow.With(HttpMethod.Put, address + "/match", version, new { key, nomenclatureId = target, onlyUnmatched, remember });
        async Task<Guid[]> LinksAsync() => Assert.Single(await RateMatchFlow.RowsAsync(editor, revision))
            .GetProperty("materials").EnumerateArray().Select(m => m.GetProperty("nomenclatureId").GetGuid()).ToArray();

        var response = await editor.SendAsync(Match(second, onlyUnmatched: true, remember: false));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        version = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetString()!;
        Assert.Equal([first, second], await LinksAsync());

        var noOp = await editor.SendAsync(Match(first, onlyUnmatched: true));
        Assert.True(noOp.IsSuccessStatusCode, await noOp.Content.ReadAsStringAsync());
        var result = await noOp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, result.GetProperty("matched").GetInt32());
        Assert.Equal(0, result.GetProperty("memory").GetProperty("remembered").GetInt32());
        Assert.Equal(version, result.GetProperty("version").GetString());

        var replace = await editor.SendAsync(Match(first, onlyUnmatched: false, remember: false));
        Assert.True(replace.IsSuccessStatusCode, await replace.Content.ReadAsStringAsync());
        Assert.Equal([first, first], await LinksAsync());
    }

    [Fact]
    public async Task Перенос_использует_подтверждённое_происхождение_и_оставляет_историю()
    {
        var seed = new ResourceMatchingTests(host);
        var first = await seed.NomenclatureAsync($"Кабель {Guid.NewGuid():N}");
        var second = await seed.NomenclatureAsync($"Провод {Guid.NewGuid():N}");
        var archivedTarget = await seed.NomenclatureAsync($"Труба {Guid.NewGuid():N}");
        var code = ResourceMatchingTests.UniqueCode();
        var index = Guid.NewGuid().ToString("N");
        var name = $"Кабель {index}";
        var conflict = $"Провод {index}";
        var archived = $"Труба {index}";
        var old = Legacy(ResourceMatchKind.Code, code, first);
        var opposed = Legacy(ResourceMatchKind.Name, conflict, second);
        var obsolete = Legacy(ResourceMatchKind.Name, archived, archivedTarget);
        var unresolved = Legacy(ResourceMatchKind.Name, $"Без вхождения {index}", first);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
        var catalog = scope.ServiceProvider.GetRequiredService<IModuleCatalog>();
        db.ResourceMatches.AddRange(old, opposed, obsolete, unresolved);
        await db.SaveChangesAsync();

        var (_, revision, _) = await seed.RevisionAsync(
            new EstimateMaterialDraft(name, 1m, code, "м", first, ResourceMatchId: old.Id),
            new EstimateMaterialDraft(name, 2m, code, "1000 м", first, ResourceMatchId: old.Id),
            new EstimateMaterialDraft(conflict, 1m, $"первый-{index}", "м", second, ResourceMatchId: opposed.Id),
            new EstimateMaterialDraft(conflict, 2m, $"ручной-{index}", "м", first),
            new EstimateMaterialDraft(archived, 4m, "архив", "м", archivedTarget, ResourceMatchId: obsolete.Id));
        await new WorkTypeSeed(host).ArchiveAsync(archivedTarget);
        await LegacyResourceMatches.RecoverAsync(db, catalog, NullLogger.Instance, CancellationToken.None);
        Assert.Equal(LegacyResourceMatchStatus.Migrated, old.LegacyStatus);
        Assert.Equal(LegacyResourceMatchStatus.Conflict, opposed.LegacyStatus);
        Assert.Equal(LegacyResourceMatchStatus.Unresolved, unresolved.LegacyStatus);
        Assert.Equal(LegacyResourceMatchStatus.Unresolved, obsolete.LegacyStatus);
        Assert.False(await db.ResourceMatches.AnyAsync(m => m.Kind == ResourceMatchKind.NameAndUnit &&
            (m.SourceText == conflict || m.SourceText == archived)));
        var added = await db.ResourceMatches.Where(m => m.Kind == ResourceMatchKind.NameAndUnit && m.SourceText == name).ToListAsync();
        Assert.Equal(["1000 м", "м"], added.Select(m => m.SourceUnit).Order(StringComparer.Ordinal));
        Assert.All(added, m => Assert.Equal(first, m.NomenclatureId));

        var editor = await EstimateImportFlow.EditorAsync(host);
        var list = await editor.GetFromJsonAsync<JsonElement>($"/api/plan/resource-matches?query={index}");
        Assert.Contains(list.GetProperty("items").EnumerateArray(), m => m.GetProperty("id").GetGuid() == opposed.Id &&
            m.GetProperty("legacyStatus").GetString() == "conflict");
        var stored = Assert.Single(await RateMatchFlow.RowsAsync(editor, revision)).GetProperty("materials").EnumerateArray().ToArray();
        Assert.Equal(first, stored[3].GetProperty("nomenclatureId").GetGuid());
        Assert.Equal(archivedTarget, stored[4].GetProperty("nomenclatureId").GetGuid());

        db.ResourceMatches.RemoveRange(added);
        await db.SaveChangesAsync();
        await LegacyResourceMatches.RecoverAsync(db, catalog, NullLogger.Instance, CancellationToken.None);
        Assert.False(await db.ResourceMatches.AnyAsync(m => m.Kind == ResourceMatchKind.NameAndUnit && m.SourceText == name));
    }

    private static ResourceMatch Legacy(ResourceMatchKind kind, string source, Guid target) =>
        ResourceMatch.Create(ResourceMatchKey.Legacy(kind, source)!, target, null, null);
}
