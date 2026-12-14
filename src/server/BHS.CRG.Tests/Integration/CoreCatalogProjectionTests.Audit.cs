using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class CoreCatalogProjectionTests
{
    [Theory]
    [InlineData("coerce", "42")]
    [InlineData("remove", null)]
    public async Task AuditCanRepairOldLockedEmployeeField(string action, string? expected)
    {
        using var seed = fixture.Services.CreateScope();
        var m = seed.ServiceProvider.GetRequiredService<IMediator>();
        var types = seed.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var records = seed.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        await types.AddAsync(DocumentType.Create("Лицо", CoreRecordTypes.PersonCode, DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared));
        await types.SaveChangesAsync();
        var type = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Employee)))!;
        // Старой копии ещё разрешалось хранить это значение, а фактическая связь живёт отдельно.
        var employee = DomainObject.Create(type.Id, "Сотрудник из старой копии",
            JsonDocument.Parse("""{"ТабельныйНомер":"0421","УчётнаяЗапись":42}"""), CatalogScope.System, null);
        await records.AddAsync(employee);
        await records.SaveChangesAsync();

        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        var route = $"/api/document-types/{type.Id}/audit";
        var report = (await http.GetFromJsonAsync<DocumentTypeAuditReport>(route))!;
        var finding = Assert.Single(report.Findings, finding => finding.InstanceId == employee.Id && finding.Path == "УчётнаяЗапись");
        Assert.Equal("value-type", finding.Code);
        using var response = await http.PostAsJsonAsync(route + "/apply",
            new { fixes = new[] { new AuditFix(employee.Id, action, finding.Path) } });
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<ApplyAuditFixesResult>())!;
        Assert.Equal(1, result.Applied);
        Assert.Equal(0, result.Skipped);

        using var read = fixture.Services.CreateScope();
        var saved = (await read.ServiceProvider.GetRequiredService<IRepository<DomainObject>>().GetByIdAsync(employee.Id))!;
        Assert.Equal(expected, saved.Data.RootElement.TryGetProperty(finding.Path, out var value) ? value.GetString() : null);
    }
}
