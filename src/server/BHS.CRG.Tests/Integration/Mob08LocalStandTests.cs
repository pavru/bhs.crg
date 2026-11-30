using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BHS.CRG.Application.Settings;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Unlisted;
using Microsoft.EntityFrameworkCore;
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
        var (_, office) = await world.UserAsync("MOB-08", WorkModule.DevicesManage, WorkModule.SitesAll,
            WorkModule.UnlistedRead, WorkModule.ReportReview);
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
                replacements = new[]
                {
                    await ReplacementAsync(host, manager, await world.EmployeeAsync(directory, $"Замена после утери {i}"),
                        site, cable.Id, variant.Id, pin, afterLoss: true),
                    await ReplacementAsync(host, manager, await world.EmployeeAsync(directory, $"Замена после истечения {i}"),
                        site, cable.Id, variant.Id, pin, afterLoss: false),
                },
            });
        }
        var staging = Path.Combine(folder, "fixtures.tmp");
        await File.WriteAllTextAsync(staging, JsonSerializer.Serialize(fixtures));
        File.Move(staging, Path.Combine(folder, "fixtures.json"), overwrite: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        while (!File.Exists(Path.Combine(folder, "stop")))
            await Task.Delay(500, timeout.Token);
    }

    private static async Task<object> ReplacementAsync(Mob07StandHost host, HttpClient office, Guid employee,
        Guid site, Guid work, Guid variant, string pin, bool afterLoss)
    {
        var date = afterLoss ? "2026-11-29" : "2026-11-30";
        using var phone = host.CreateClient();
        var first = await FieldReportClient.ConnectAsync(office, phone, employee);
        var old = await FieldReportClient.RotateAsync(phone, first);
        var field = new FieldReportClient(phone);
        var classifier = await phone.GetFromJsonAsync<JsonElement>("/api/field/v1/references/classifier");
        var unit = classifier.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == work)
            .GetProperty("unitId").GetGuid();
        var sourceId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var photoId = Guid.NewGuid();
        var createId = Guid.NewGuid();
        var submitId = Guid.NewGuid();
        object Report(Guid id, Guid action, Guid? construction) => new
        {
            id, date, changeId = action, shift = "day", hours = 8, constructionId = construction,
            unlistedSiteName = construction is null ? "Новая стройка" : null,
            lines = new[] { new { id = lineId, workTypeId = work, unitId = unit, variantId = variant, volume = 2,
                photos = new[] { new { id = photoId, originalName = "proof.jpg" } } } },
        };
        using var targetDraft = await field.CreateAsync(Report(targetId, Guid.NewGuid(), site));
        var target = await FieldReportClient.ReadAsync(targetDraft, HttpStatusCode.Created);
        using var targetSubmit = await field.SubmitAsync(targetId, Version(target), Guid.NewGuid());
        target = await FieldReportClient.ReadAsync(targetSubmit, HttpStatusCode.OK);
        using var sourceDraft = await field.CreateAsync(Report(sourceId, createId, null));
        var source = await FieldReportClient.ReadAsync(sourceDraft, HttpStatusCode.Created);
        using var sourceSubmit = await field.SubmitAsync(sourceId, Version(source), submitId);
        var submitted = await FieldReportClient.ReadAsync(sourceSubmit, HttpStatusCode.OK);
        using var bind = AssignmentWorld.Versioned(HttpMethod.Post, $"{UnlistedOfficeEndpoints.Path}/{sourceId}/bind",
            Version(submitted), new { constructionId = site, changeId = Guid.NewGuid(), targetId, targetVersion = Version(target) });
        using var bound = await office.SendAsync(bind);
        await FieldReportClient.ReadAsync(bound, HttpStatusCode.OK);

        if (afterLoss)
            await FieldReportClient.RevokeAsync(office, old, "lost");
        else
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            await db.DeviceSessions.Where(session => session.Id == old.DeviceId)
                .ExecuteUpdateAsync(write => write.SetProperty(session => session.SessionExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        var devices = await office.GetFromJsonAsync<JsonElement>($"/api/work/devices/employees/{employee}");
        var version = Version(devices.EnumerateArray().Single(row => row.GetProperty("deviceId").GetGuid() == old.DeviceId));
        using var replace = AssignmentWorld.Versioned(HttpMethod.Post, $"/api/work/devices/{old.DeviceId}/replacement-invitations",
            version, new { changeId = Guid.NewGuid(), serverUrl = host.Address(true), transport = "https-pinned", keyFingerprint = pin });
        using var response = await office.SendAsync(replace);
        var invitation = await FieldReportClient.ReadAsync(response, HttpStatusCode.OK);
        return new
        {
            invitation, employee, instance = old.InstanceId, oldDevice = old.DeviceId,
            oldAccess = old.AccessToken, oldRefresh = old.RefreshToken,
            previousRefresh = first.RefreshToken, date, sourceId, targetId, lineId, photoId, createId, submitId,
            site, work, unit, variant, sourceVersion = Version(source), cachedTarget = afterLoss ? target : (JsonElement?)null,
        };
    }

    private static string? Version(JsonElement row) => row.GetProperty("version").GetString();
}
