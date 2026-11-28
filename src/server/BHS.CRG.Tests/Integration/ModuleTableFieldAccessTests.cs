using System.Text.Json;
using BHS.CRG.Api.Modules.Tables;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.DataSnapshots;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Reconciliation;
using BHS.CRG.Application.Tables;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Reconciliation;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Tables;
using BHS.CRG.Modules.Work;
using Mediator;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;
using ComparisonOperator = BHS.CRG.Application.Reconciliation.ComparisonOperator;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class ModuleTableFieldAccessTests(IntegrationTestFixture fixture)
{
    private const string Record = "TableFieldAccessProbe";
    private const string Address = "work.probe_fields";
    private const string Control = "work.probe_plain";
    private const string PolicyOnly = "work.probe_policy_only";
    private const string SchemaRight = WorkModule.ReportRead;
    private const string ColumnRight = WorkModule.ReportReview;
    private static readonly string[] Selected = ["Number", "Amount", "Inherited", "Collision", "Quantity"];

    [Fact]
    public async Task Права_эффективной_схемы_применяются_на_всех_путях_таблицы()
    {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var tables = sp.GetRequiredService<ModuleTableService>();
        var rows = sp.GetRequiredService<ProbeRows>();
        var narrow = Access(ColumnRight);
        var schemaOnly = Access(SchemaRight);
        var all = Access(SchemaRight, ColumnRight);

        var (initial, _) = await tables.DescribeAsync(Address, narrow, default);
        Assert.DoesNotContain(initial!.Columns, c => c.Key == "Amount");
        Assert.Null(Assert.Single(initial.Columns, c => c.Key == "Collision").Unavailable);
        await PublishSchemaAsync(sp.GetRequiredService<AppDbContext>());

        var (description, _) = await tables.DescribeAsync(Address, narrow, default);
        foreach (var key in new[] { "Amount", "Inherited", "Collision" })
        {
            var column = Assert.Single(description!.Columns, c => c.Key == key);
            Assert.Equal(TableColumnReasons.NoRight, column.Unavailable);
            Assert.Equal(SchemaRight, column.Requires);
            Assert.Equal(TableColumnReasons.NoRightText("поля схемы"), column.Reason);
        }
        var collision = Assert.Single(description!.Columns, c => c.Key == "Collision");
        Assert.Equal("Явная колонка", collision.Label);
        Assert.True(collision.System);
        Assert.Contains("contains", collision.Operators);
        var (onlySchema, _) = await tables.DescribeAsync(Address, schemaOnly, default);
        var explicitDenied = Assert.Single(onlySchema!.Columns, c => c.Key == "Collision");
        Assert.Equal(ColumnRight, explicitDenied.Requires);
        Assert.Equal(TableColumnReasons.NoRightText("явная колонка"), explicitDenied.Reason);
        Assert.Null(Assert.Single(onlySchema.Columns, c => c.Key == "Amount").Unavailable);
        var (neither, _) = await tables.DescribeAsync(Address, Access(), default);
        Assert.Equal(SchemaRight, Assert.Single(neither!.Columns, c => c.Key == "Collision").Requires);

        var (hidden, _) = await tables.ReadAsync(Address, narrow, new(Selected, Totals: ["Amount", "Quantity"]), default);
        Assert.Equal(new[] { "Number", "Quantity" }, Assert.Single(hidden!.Rows).Keys);
        Assert.Equal(5m, hidden.Totals!["Quantity"].Sum);
        Assert.False(hidden.Totals.ContainsKey("Amount"));
        Assert.DoesNotContain("Amount", rows.Last!.Columns);
        var (opened, _) = await tables.ReadAsync(Address, all, new(Selected, Totals: ["Amount"]), default);
        var fullRow = Assert.Single(opened!.Rows);
        Assert.Equal(173m, fullRow["Amount"]);
        Assert.Equal("унаследовано", fullRow["Inherited"]);
        Assert.Equal("явное значение", fullRow["Collision"]);
        Assert.Equal(173m, opened.Totals!["Amount"].Sum);

        var before = rows.Calls;
        foreach (var request in new TableRequest[]
        {
            new(Filter: """{"type":"condition","column":"Amount","op":"gt","value":"100"}"""),
            new(Filter: """{"type":"condition","column":"Collision","op":"contains","value":"явное"}"""),
            new(Sort: [new("Amount", true)]),
        })
        {
            var (result, denied) = await tables.ReadAsync(Address, narrow, request, default);
            Assert.Null(result);
            Assert.Equal(403, denied!.Status);
        }
        Assert.Equal(before, rows.Calls);

        var export = sp.GetRequiredService<ModuleTableExport>();
        var (xlsx, _) = await export.ExportAsync(Address, narrow, new(Selected, null, null, null), default);
        using var book = new XSSFWorkbook(new MemoryStream(xlsx!.Bytes));
        var cells = book.GetSheetAt(0).Cast<IRow>().SelectMany(r => r.Cells).ToList();
        Assert.Contains(cells, cell => cell.CellType == CellType.String && cell.StringCellValue == "Проба");
        Assert.DoesNotContain(cells, cell => cell.CellType == CellType.Numeric && cell.NumericCellValue == 173);

        var source = await CreateSourceAsync(sp, Address, all);
        var snapshot = sp.GetRequiredService<IDataSnapshotService>();
        var restricted = await snapshot.GetSourceAsync(source.Id, narrow);
        Assert.Empty(Assert.Single(restricted!.Columns, c => c.Name == "Amount").SampleValues);
        var allowed = await snapshot.GetSourceAsync(source.Id, all);
        Assert.Contains("173", Assert.Single(allowed!.Columns, c => c.Name == "Amount").SampleValues);
        var db = sp.GetRequiredService<AppDbContext>();
        var stored = await db.DataSetSources.FindAsync(source.Id);
        Assert.Equal(BHS.CRG.Domain.DataSets.DataSetSource.UnstoredRowCount, stored!.CachedRowCount);
        Assert.DoesNotContain("173", stored.CachedSchema);
    }

    [Fact]
    public async Task Политика_без_полей_закрывает_общую_печать_и_запуск_сверки()
    {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var access = Access(SchemaRight, ColumnRight);
        var protectedSource = await CreateSourceAsync(sp, PolicyOnly, access);
        var control = await CreateSourceAsync(sp, Control, access);
        var m = sp.GetRequiredService<IMediator>();
        var kind = await m.Send(new CreateDocumentTypeCommand("Акт пробы", "FieldPolicyAct", DocumentTypeKind.Document,
            null, JsonDocument.Parse("""{"fields":[{"key":"Таблица","type":"table"}]}""")));
        var construction = await m.Send(new CreateConstructionCommand("Проба политики полей", access.UserId!.Value));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        var doc = await m.Send(new AddDocumentToSetCommand(set.Id, kind.Id));

        var datasets = sp.GetRequiredService<IDataSetService>();
        var denial = await Assert.ThrowsAsync<ConflictException>(() =>
            datasets.CreateBindingAsync(new(doc.Id, protectedSource.Id, "Таблица", null), default, access));
        Assert.Contains("колонки, закрытые отдельным правом", denial.Message);
        Assert.NotNull(await datasets.CreateBindingAsync(new(doc.Id, control.Id, "Таблица", null), default, access));

        var rows = sp.GetRequiredService<ProbeRows>();
        var before = rows.Calls;
        var rejected = await RunAsync(m, protectedSource.Id, access);
        Assert.Equal(ReconciliationRunStatus.Failed, rejected.Status);
        Assert.Contains("колонки, закрытые отдельным правом", rejected.Error);
        Assert.Equal(before, rows.Calls);
        Assert.Equal(ReconciliationRunStatus.Completed, (await RunAsync(m, control.Id, access)).Status);
    }

    private static async Task<ReconciliationRun> RunAsync(IMediator m, Guid source, DataAccess access)
    {
        var side = new ReconciliationSide(source, ["Number"], "Quantity");
        var spec = JsonSerializer.SerializeToDocument(new ReconciliationSpec(side, side, new(ComparisonOperator.Equal)),
            ReconciliationSpecJson.Options);
        var definition = await m.Send(new CreateReconciliationCommand("Проба", CatalogScope.System, null, spec));
        return await m.Send(new RunReconciliationCommand(definition.Id, access));
    }

    private static async Task<DataSetSourceDto> CreateSourceAsync(IServiceProvider sp, string address, DataAccess access)
    {
        var datasets = sp.GetRequiredService<IDataSetService>();
        var file = await datasets.CreateSystemFileAsync(new CreateSystemFileInput("System", null, null), default);
        return await datasets.CreateSourceAsync(file.Id, new CreateSourceInput(address, $"system:table:{address}", null),
            access, default);
    }

    private static async Task PublishSchemaAsync(AppDbContext db)
    {
        var parent = DocumentType.Create("Родитель пробы", Record + "Parent", DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[{"key":"Inherited","type":"text"}]}"""), "core", TypeVisibility.Shared);
        var child = DocumentType.Create("Тип пробы", Record, DocumentTypeKind.Composite, parent.Id,
            JsonDocument.Parse("""{"fields":[{"key":"Amount","type":"number"},{"key":"Collision","type":"number"}]}"""),
            "core", TypeVisibility.Shared);
        db.DocumentTypes.AddRange(parent, child);
        await db.SaveChangesAsync();
    }

    private WebApplicationFactory<Program> CreateHost()
    {
        var table = new ModuleTable("probe_fields", "Проба таблицы", "запись", "work", ModuleTableIsolation.None,
            ModuleTableBoundary.Only("Отдаёт все строки пробы"),
            [new("Number", "Номер", ModuleTableColumnKind.Text),
             new("Quantity", "Количество", ModuleTableColumnKind.Number),
             new("Collision", "Явная колонка", ModuleTableColumnKind.Text, Requires: ColumnRight, Hides: "явная колонка")],
            typeof(ProbeRows), Record, RecordFieldAccess: new(SchemaRight, "поля схемы"));
        var noExplicitRight = table with
        {
            Code = "probe_policy_only", RecordType = "EmptyFieldAccessProbe", Columns = [.. table.Columns.Take(2)],
        };
        var catalog = new ModuleTableCatalog([new ProbeModule(
            [table, noExplicitRight, noExplicitRight with { Code = "probe_plain", RecordFieldAccess = null }])]);
        // Печать и сверку проверяем на политике схемы, для которой нет явного права колонки.
        return fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(catalog);
            services.AddScoped<ProbeRows>();
            foreach (var entry in catalog.All)
                services.AddScoped<ISystemDataProvider>(sp => new ModuleTableDataProvider(entry,
                    sp.GetRequiredService<ModuleTableService>()));
        }));
    }

    private static DataAccess Access(params string[] rights) =>
        DataAccess.Of(Guid.NewGuid(), "Читатель пробы", ["work", "core.datasets.read", "core.datasets.edit", .. rights], ["work", "id"]);

    private sealed class ProbeModule(IReadOnlyList<ModuleTable> tables) : IAppModule
    {
        public string Code => "work";
        public string Title => "Проба таблиц";
        public IReadOnlyList<AppPermission> Permissions => new WorkModule().Permissions;
        public IReadOnlyList<string> RoutePrefixes => ["/api/work"];
        public IReadOnlyList<ModuleTable> Tables => tables;
        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
        public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
        public Task InitializeAsync(IServiceProvider services, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class ProbeRows : IModuleTableRows
    {
        public int Calls { get; private set; }
        public ModuleTableQuery? Last { get; private set; }

        public Task<ModuleTablePage> ReadAsync(ModuleTableQuery query, CancellationToken ct)
        {
            Calls++;
            Last = query;
            var row = new Dictionary<string, object?>
            {
                ["Number"] = "Проба", ["Quantity"] = 5m, ["Amount"] = 173m,
                ["Inherited"] = "унаследовано", ["Collision"] = "явное значение",
            };
            var totals = query.Totals!.Keys.ToDictionary(key => key, key => new TableTotal(1, 0, (decimal)row[key]!));
            return Task.FromResult(new ModuleTablePage(query.Limit == 0 ? [] : [row], 1, totals));
        }
    }
}
