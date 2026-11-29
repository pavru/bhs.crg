using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BHS.CRG.Application.Settings;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed class Mob08LocalStandFactAttribute : FactAttribute
{
    public Mob08LocalStandFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BHS_MOB08_STAND")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BHS_MOB08_PFX")))
            Skip = "Выделенный стенд для Android-приёмки MOB-08 запускается вручную.";
    }
}

public sealed class Mob08LocalStandTests
{
    [Mob08LocalStandFact]
    public async Task HostReferencesAndReportsUntilAcceptanceFinishes()
    {
        var folder = Environment.GetEnvironmentVariable("BHS_MOB08_STAND")!;
        var certificateFile = Environment.GetEnvironmentVariable("BHS_MOB08_PFX")!;
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificateFile, "bhs-test-only");
        await using var host = new Mob07StandHost("mob08_live", certificate);
        await host.InitializeAsync();
        var world = new AssignmentWorld(host);
        await world.ResetAsync();
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IAppSettingsStore>()
            .SetAsync(AppSettingKeys.ProductName, "Отчёты MOB-08");
        var directory = await world.DirectoryAsync();
        var withoutSite = await world.EmployeeAsync(directory, "Монтажник без назначений");
        var site = await world.SiteAsync("Северная", "Asia/Vladivostok");
        var variants = new WorkVariantSeed(host);
        var (variantType, cable, _) = await variants.SetUpAsync();
        var variant = await variants.VariantAsync(variantType, cable, "в трубе");
        var types = new WorkTypeSeed(host);
        var nomenclature = await types.TypeAsync(TestDirectories.NomenclatureCode, "Номенклатура");
        await TestDirectories.AssignRolesAsync(scope.ServiceProvider);
        var material = await types.RecordAsync(nomenclature.Id, "Кабель ВВГнг");

        var pin = "sha256/" + Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
        var (_, office) = await world.UserAsync("MOB-08", WorkModule.DevicesManage, WorkModule.SitesAll);
        using var manager = office;
        async Task<JsonElement> InviteAsync(Guid id)
        {
            using var response = await manager.PostAsJsonAsync($"/api/work/devices/employees/{id}/invitations",
                new { serverUrl = host.Address(true), transport = "https-pinned", keyFingerprint = pin });
            response.EnsureSuccessStatusCode();
            return await AssignmentWorld.JsonAsync(response);
        }

        var fixtures = new List<object>();
        for (var i = 0; i < 3; ++i)
        {
            var employee = await world.EmployeeAsync(directory, $"Монтажник {i + 1}");
            await world.AssignedAsync(employee, site, AssignmentKind.Installer, "2026-11-29", "2026-12-02");
            fixtures.Add(new
            {
                assigned = await InviteAsync(employee), unassigned = await InviteAsync(withoutSite),
                site, work = cable.Id, variant = variant.Id, material = material.Id,
            });
        }
        var staging = Path.Combine(folder, "fixtures.tmp");
        await File.WriteAllTextAsync(staging, JsonSerializer.Serialize(fixtures));
        File.Move(staging, Path.Combine(folder, "fixtures.json"), overwrite: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        while (!File.Exists(Path.Combine(folder, "stop")))
            await Task.Delay(500, timeout.Token);
    }
}
