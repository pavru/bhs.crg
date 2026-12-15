using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Activity;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Costs;
using BHS.CRG.Modules.Costs.Data;
using Mediator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

/// <summary>
/// Оснастка проверок строк счёта (C2, issue #1078): хост со своей базой, посев и помощники.
///
/// <para>Своим файлом — не ради порядка, а по храповику размера (#1041): проверок у строк счёта много,
/// и вместе с оснасткой один файл перешагнул порог. Разделено по ЗАНЯТИЯМ: здесь то, чем проверки
/// пользуются, в <see cref="InvoiceLineTests" /> — набор строк и его отказы, в
/// <see cref="InvoiceParsedStateTests" /> — переход «разобран» и отбор «Разобрать».</para>
///
/// <para>⚠️ Посев статический, и это не оптимизация: xUnit создаёт новый экземпляр класса на КАЖДЫЙ
/// тест, а типы «Организация» и «Номенклатура» с их записями обязаны завестись один раз. Оба класса
/// проверок делят один хост и один посев — второй хост означал бы вторую базу и второй прогон
/// миграций.</para>
/// </summary>
[Collection("Integration")]
public abstract class InvoiceLineTestBase(InvoiceLineHost host)
    : IClassFixture<InvoiceLineHost>, IAsyncLifetime
{
    private const string Password = "Test#12345";

    // Статические по той же причине, что у C1: xUnit создаёт новый экземпляр класса на каждый тест, а
    // посев (типы, организации, позиции номенклатуры) обязан случиться один раз.
    private static readonly SemaphoreSlim SeedGate = new(1, 1);
    protected static Guid supplier;
    protected static Guid payer;
    protected static Guid cable;
    protected static Guid conduit;

    /// <summary>
    /// Посев со старой схемой номенклатуры. Числовой внешний ключ требует сверки, поэтому проекция
    /// сохраняет открытую схему заказчика. Системную номенклатуру проверяет чистый хост UNF-02.
    /// </summary>
    public async Task InitializeAsync()
    {
        await SeedGate.WaitAsync();
        try
        {
            if (supplier != Guid.Empty) return;

            var organizations = await TypeAsync(TestDirectories.OrganizationCode, "Организация");
            var nomenclature = await TypeAsync(TestDirectories.NomenclatureCode, "Номенклатура",
                """{"fields":[{"key":"КлючВ1С","title":"Старый внешний ключ","type":"number"}]}""");

            using (var scope = host.Services.CreateScope())
                await scope.ServiceProvider.ProjectModuleTypesAsync();

            supplier = await EntryAsync(organizations, "ООО «Кабель-Торг»");
            payer = await EntryAsync(organizations, "ООО «Наша компания»");
            cable = await EntryAsync(nomenclature, "Кабель ВВГнг-LS 3х2,5");
            conduit = await EntryAsync(nomenclature, "Труба гофрированная 20 мм");
        }
        finally
        {
            SeedGate.Release();
        }
    }

    public virtual Task DisposeAsync() => Task.CompletedTask;

    // ── Помощники ─────────────────────────────────────────────────────────────

    /// <summary>Строка счёта так, как её присылает форма.</summary>
    protected static Dictionary<string, object?> Line(
        Guid? nomenclature, decimal quantity, decimal price, decimal? rate = null, string? text = null,
        decimal? amount = null, decimal? vat = null, Guid? id = null) =>
        new()
        {
            ["id"] = id?.ToString(),
            ["nomenclature"] = nomenclature is { } value ? Reference(value) : null,
            ["supplierText"] = text,
            ["quantity"] = quantity,
            ["price"] = price,
            ["vatRate"] = rate,
            ["vatAmount"] = vat,
            ["amount"] = amount,
        };

    protected static Dictionary<string, object?> Reference(Guid id) =>
        new() { ["$ref"] = "catalog", ["entryId"] = id.ToString() };

    protected static async Task<JsonElement> LinesAsync(
        HttpClient client, Guid invoice, object[] lines)
    {
        var response = await client.PutAsJsonAsync($"/api/costs/invoices/{invoice}/lines", new { lines });
        await OkAsync(response);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>
    /// Завести счёт. <paramref name="complete" /> — с обязательными полями шапки, кроме суммы к оплате.
    /// <paramref name="total" /> — сумма к оплате; она тоже обязательна для «разобран» (change
    /// <c>costs-invoice-screen-01-parsed-amount</c>), но сойтись обязана со строками, которых здесь ещё нет.
    /// Поэтому «разобран» сразу после <c>CreateAsync(client, complete: true)</c> отказывает «Сумма к оплате»:
    /// сумму называет тест здесь, либо её ставит <see cref="AllocatedLinesAsync" />.
    /// </summary>
    protected static async Task<Guid> CreateAsync(HttpClient client, bool complete = false, decimal? total = null)
    {
        var requisites = new Dictionary<string, object?>
        {
            ["Номер"] = $"СЧ-{Guid.NewGuid().ToString()[..6]}",
            ["Дата"] = "2026-09-29",
            ["Поставщик"] = Reference(supplier),
            ["Плательщик"] = complete ? Reference(payer) : null,
        };
        if (total is { } sum) requisites["Итого"] = sum;

        var response = await client.PostAsJsonAsync("/api/costs/invoices", new { requisites });
        await OkAsync(response);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>
    /// Сколько ЗАПИСЕЙ «строки счёта изменены» стоит в журнале у этого счёта — сырых, а не рядов: правки
    /// строк одной сессии сворачиваются в один ряд (ТЗ COST-6), а здесь считается, сколько раз писали.
    /// </summary>
    protected async Task<int> RecordsAsync(Guid invoice)
    {
        using var scope = host.Services.CreateScope();
        var journal = scope.ServiceProvider.GetRequiredService<IActivityLog>();
        return (await journal.ExportAsync())
            .Count(r => r.Action == "costs.invoice.lines" && r.TargetId == invoice.ToString());
    }

    /// <summary>
    /// Стройка с разделами — своя на каждый тест: разноска ссылается на неё, а посев общий статический,
    /// и чужая стройка, удалённая соседним тестом, выглядела бы здесь потерей.
    /// </summary>
    protected async Task<(Guid Site, Guid[] Sections)> SiteAsync(string name, params string[] sections)
    {
        using var scope = host.Services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        var site = await mediator.Send(new CreateConstructionCommand($"{name} {Guid.NewGuid().ToString()[..6]}", Guid.NewGuid()));
        var created = new List<Guid>();
        foreach (var section in sections)
            created.Add((await mediator.Send(new CreateSectionCommand(site.Id, section))).Id);

        return (site.Id, [.. created]);
    }

    protected static Dictionary<string, object?> Part(
        Guid site, decimal? quantity = null, decimal? amount = null, Guid? section = null, Guid? id = null) =>
        new()
        {
            ["id"] = id?.ToString(),
            ["construction"] = site.ToString(),
            ["section"] = section?.ToString(),
            ["quantity"] = quantity,
            ["amount"] = amount,
        };

    protected static Task<HttpResponseMessage> AllocateRawAsync(
        HttpClient client, Guid invoice, Guid line, object[] parts) =>
        client.PutAsJsonAsync($"/api/costs/invoices/{invoice}/lines/{line}/allocation", new { parts });

    protected static async Task<JsonElement> AllocateAsync(HttpClient client, Guid invoice, Guid line, object[] parts)
    {
        var response = await AllocateRawAsync(client, invoice, line, parts);
        await OkAsync(response);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>
    /// Строки, каждая разнесённая целиком на одну стройку, — счёт, которому до «разобран» (F1) не
    /// хватает только решения человека. Строки — с количеством.
    ///
    /// <para>Суммы к оплате у счёта нет — она ставится равной сумме строк: сумма обязательна для
    /// «Разобран» (change <c>costs-invoice-screen-01-parsed-amount</c>), а «не хватает только решения»
    /// без неё было бы неправдой. Названная до вызова сумма не трогается — расхождение тест ставит сам.</para>
    ///
    /// <para>⚠️ Поставленная здесь сумма — правка шапки: новая версия счёта и запись «счёт изменён» в
    /// журнале. Тесту, который считает правки или держит версию, прочитанную до вызова, — называть сумму в
    /// <see cref="CreateAsync" />, как <c>CostsJournalSeriesTests</c>.</para>
    /// </summary>
    protected async Task<JsonElement> AllocatedLinesAsync(HttpClient client, Guid invoice, object[] lines)
    {
        var view = await LinesAsync(client, invoice, lines);
        var (site, _) = await SiteAsync("Стройка");

        foreach (var line in view.GetProperty("lines").EnumerateArray().ToList())
            view = await AllocateAsync(client, invoice, line.GetProperty("id").GetGuid(),
                [Part(site, quantity: line.GetProperty("quantity").GetDecimal())]);

        if ((await ReadAsync(client, invoice)).GetProperty("requisites").TryGetProperty("Итого", out var total)
            && total.ValueKind == JsonValueKind.Number)
            return view;

        var sum = view.GetProperty("lines").EnumerateArray()
            .Sum(l => l.GetProperty("amount").ValueKind == JsonValueKind.Number ? l.GetProperty("amount").GetDecimal() : 0m);
        var saved = await client.PutAsJsonAsync($"/api/costs/invoices/{invoice}",
            new { requisites = await RequisitesWithAsync(client, invoice, "Итого", sum) });
        await OkAsync(saved);
        return await saved.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Статья с приметой — посев общий, и одноимённая статья соседнего теста дала бы отказ «уже есть».</summary>
    protected static async Task<(Guid Id, string Name)> ArticleAsync(HttpClient client, string name)
    {
        var unique = $"{name} {Guid.NewGuid().ToString()[..6]}";
        var response = await client.PostAsJsonAsync("/api/costs/articles", new { name = unique });
        await OkAsync(response);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (created.GetProperty("id").GetGuid(), unique);
    }

    protected static Dictionary<string, object?> ArticlePart(Guid article, decimal? quantity = null, decimal? amount = null) =>
        new() { ["article"] = article.ToString(), ["quantity"] = quantity, ["amount"] = amount };

    protected static Dictionary<string, object?> With(Dictionary<string, object?> part, string key, Guid value)
    {
        part[key] = value.ToString();
        return part;
    }

    /// <summary>Идентификатор строки счёта по её номеру в ответе.</summary>
    protected static Guid LineId(JsonElement view, int ordinal) =>
        view.GetProperty("lines")[ordinal - 1].GetProperty("id").GetGuid();

    protected static async Task<JsonElement> ReadAsync(HttpClient client, Guid invoice) =>
        await client.GetFromJsonAsync<JsonElement>($"/api/costs/invoices/{invoice}");

    /// <summary>Реквизиты счёта, как их отдаёт сервер, с одним изменённым полем.</summary>
    protected static async Task<JsonElement> RequisitesWithAsync(HttpClient client, Guid invoice, string key, object value)
    {
        var requisites = (await ReadAsync(client, invoice)).GetProperty("requisites");
        var patched = JsonSerializer.Deserialize<Dictionary<string, object?>>(requisites.GetRawText())!;
        patched[key] = value;
        return JsonSerializer.SerializeToElement(patched);
    }

    protected static async Task OkAsync(HttpResponseMessage response) =>
        Assert.True(response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

    protected async Task<Guid> TypeAsync(string code, string name, string schema = """{"fields":[]}""")
    {
        using var scope = host.Services.CreateScope();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();

        var found = await types.FindAsync(t => t.Code == code);
        if (found.Count == 0)
        {
            found = [DocumentType.Create(name, code, DocumentTypeKind.Composite, null,
                JsonDocument.Parse(schema), TypeOwner.Core, TypeVisibility.Shared)];
            await types.AddAsync(found[0]);
            await types.SaveChangesAsync();
        }

        // Тип — ещё не справочник: код находит организации и номенклатуру по роли (issue #1101).
        // И для найденного тоже: его мог завести тест, который о ролях не знал.
        await TestDirectories.AssignRolesAsync(scope.ServiceProvider);
        return found[0].Id;
    }

    /// <summary>
    /// Позиция номенклатуры без названия — так, как это бывает в живой базе (записи без имени в ней
    /// есть). Имя снимается запросом к базе, а не командой: команда его требует, и правильно
    /// требует — состояние это старое, а не создаваемое.
    /// </summary>
    protected async Task<Guid> NamelessAsync()
    {
        var type = await TypeAsync(TestDirectories.NomenclatureCode, "Номенклатура");
        var id = await EntryAsync(type, $"Позиция без имени {Guid.NewGuid().ToString()[..6]}");

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            """UPDATE domain_objects SET "DisplayName" = NULL WHERE "Id" = {0}""", id);
        return id;
    }

    /// <summary>Убрать запись справочника из базы — так выглядит удалённая человеком позиция.</summary>
    protected async Task ForgetAsync(Guid id)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("""DELETE FROM domain_objects WHERE "Id" = {0}""", id);
    }

    /// <summary>
    /// Запись справочника — ТАК, КАК ЕЁ ЗАВОДИТ ЭКРАН: общие данные (<c>domain_objects</c>). Сойдя с
    /// дороги экрана, тест снова начал бы подтверждать сам себя — ровно это и случилось в C1, когда
    /// помощник писал в таблицу прежней модели, из которой читал порт.
    ///
    /// <para>Заводится всегда, без поиска «нет ли уже такой». Поиск стоял здесь, пока база между
    /// прогонами не чистилась: посев второго прогона давал вторую «Трубу гофрированную». Теперь базу
    /// раз за прогон чистит хост (issue #1142), и поиск только прятал бы поломку очистки — посев молча
    /// взял бы запись прошлого прогона. Без него тест поиска упадёт на дубле и на неё укажет.</para>
    /// </summary>
    protected async Task<Guid> EntryAsync(Guid typeId, string name, params string[] aliases)
    {
        using var scope = host.Services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        var created = await mediator.Send(new CreateCommonDataEntryCommand(name, typeId,
            JsonDocument.Parse($$"""{"Наименование":"{{name}}"}"""), CatalogScope.System, null,
            aliases.Length > 0 ? aliases : null));
        return created.Id;
    }

    protected async Task<(HttpClient Client, Guid Id)> SignInAsync(string role)
    {
        var email = $"line_{Guid.NewGuid():N}@test.local";
        Guid id;

        using (var scope = host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            id = user.Id;
        }

        var client = host.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, id);
    }
}

/// <summary>
/// Хост со включённым модулем счетов и своей базой (C2, issue #1078) — по той же причине, что у
/// <see cref="InvoiceHost" />: состав системных ролей приводится при старте к объявленному, и хост с
/// другим набором модулей менял бы права ролям у соседних классов.
///
/// <para>База чистится один раз, перед первым тестом прогона
/// (<see cref="IntegrationTestFixture.InitializeAsync" />): классы этого хоста отделяют свои строки
/// меткой и за собой не убирают.</para>
///
/// <para>Не запечатан ради <see cref="InvoiceClockHost" />: тот же хост с подставным «сегодня».</para>
/// </summary>
public class InvoiceLineHost : IntegrationTestFixture
{
    private static string ConnectionString { get; } = Dedicated();

    private static string Dedicated() => TestDatabases.ConnectionString("lines");

    protected override string HostConnectionString => ConnectionString;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        var overrides = new Dictionary<string, string?>
        {
            ["Modules:Enabled"] = "id,costs",
            ["ConnectionStrings:Postgres"] = ConnectionString,
        };

        foreach (var (key, value) in overrides) builder.UseSetting(key, value);
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(overrides));
    }
}
