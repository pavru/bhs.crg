using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Unlisted;
using BHS.CRG.Tests.Work;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed class Mob09LiveFactAttribute : FactAttribute
{
    public Mob09LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("BHS_MOB09_STAND") is null)
            Skip = "Запускается на выделенных PostgreSQL, Garage и внешнем nginx вручную.";
    }
}

public sealed class Mob09LiveStandTests
{
    [Mob09LiveFact]
    public async Task Photos_roundtrip_through_external_nginx_and_real_garage()
    {
        var folder = Environment.GetEnvironmentVariable("BHS_MOB09_STAND")!;
        await using var host = new Mob09LiveHost();
        await host.InitializeAsync();
        using var office = host.CreateClient();
        await File.WriteAllTextAsync(Path.Combine(folder, "api-port"), office.BaseAddress!.Port.ToString());
        using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var (uri, fingerprint) = (await AwaitFileAsync(folder, "nginx", wait.Token)).Split() switch
        {
            [var address, var key] => (new Uri(address), key),
            _ => throw new InvalidDataException("Нужны адрес nginx и SHA-256 ключа TLS."),
        };
        using var handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) => cert is not null &&
            (errors & (System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch |
                System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable)) == 0 &&
            Fingerprint(cert) == fingerprint;
        var tests = new FieldPhotoOutboxTests(host)
        {
            FieldClient = () => new HttpClient(handler, disposeHandler: false) { BaseAddress = uri },
        };
        await tests.Office_accepts_text_and_only_the_declaring_scope_can_deliver_the_photo();
        await tests.Backup_restores_unlisted_original_and_preview_before_binding();
        await tests.Unlisted_file_is_deduplicated_before_and_after_merge(deliverBeforeBind: true, raceWithBind: false);
        await tests.Unlisted_file_is_deduplicated_before_and_after_merge(deliverBeforeBind: false, raceWithBind: false);
        await tests.Unlisted_file_is_deduplicated_before_and_after_merge(deliverBeforeBind: false, raceWithBind: true);
        await tests.Replacement_can_deliver_only_photos_from_its_transferred_scope(expired: false);
        await tests.Replacement_can_deliver_only_photos_from_its_transferred_scope(expired: true);
        if (File.Exists(Path.Combine(folder, "mobile")))
            await RunAndroidAsync(host, folder, uri, fingerprint, wait.Token);
    }

    private static async Task RunAndroidAsync(Mob09LiveHost host, string folder, Uri address, string fingerprint,
        CancellationToken ct)
    {
        var world = new PhotoWorld(host);
        await world.SeedAsync();
        var (employee, installer) = await world.Reports.InstallerAsync("Монтажник MOB-09");
        using var author = installer;
        var site = world.Reports.SiteA;
        await world.Reports.Assignments.AssignedAsync(employee, site, AssignmentKind.Installer, "2026-10-01", "2026-12-31");
        var (_, manager) = await world.Reports.ManagerAsync("Менеджер", site, WorkModule.DevicesManage);
        using var office = manager;
        using var invite = await office.PostAsJsonAsync($"/api/work/devices/employees/{employee}/invitations",
            new { serverUrl = address.GetLeftPart(UriPartial.Authority), transport = "https-pinned", keyFingerprint = $"sha256/{fingerprint}" }, ct);
        var invitation = await FieldReportClient.ReadAsync(invite, System.Net.HttpStatusCode.OK);
        var (source, line, first, second, target) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var targetBody = await world.SubmittedAsync(author, target, site, Guid.NewGuid());
        var fixture = new
        {
            invitation, source, line, first, second, target, work = world.Reports.WorkType, unit = world.Reports.Unit,
            date = ReportWorld.Day16, moment = Evening16,
        };
        await File.WriteAllTextAsync(Path.Combine(folder, "mobile-fixture.json"), JsonSerializer.Serialize(fixture), ct);
        await AwaitFileAsync(folder, "bind", ct);
        var detail = await office.GetFromJsonAsync<JsonElement>($"{UnlistedOfficeEndpoints.Path}/{source}", ct);
        var lines = detail.GetProperty("report").GetProperty("lines");
        Assert.Equal("stored", lines[0].GetProperty("photos")[0].GetProperty("state").GetString());
        Assert.Equal("pending", lines[0].GetProperty("photos")[1].GetProperty("state").GetString());
        var before = await SizeAsync(host);
        Assert.Equal(2, before.Count);
        using var request = AssignmentWorld.Versioned(HttpMethod.Post, $"{UnlistedOfficeEndpoints.Path}/{source}/bind",
            Version(detail.GetProperty("header")), new { constructionId = site, targetId = target, targetVersion = Version(targetBody), changeId = Guid.NewGuid() });
        using var response = await office.SendAsync(request, ct);
        await FieldReportClient.ReadAsync(response, System.Net.HttpStatusCode.OK);
        Assert.Equal(before, await SizeAsync(host));
        await File.WriteAllTextAsync(Path.Combine(folder, "bound"), $"{before.Count} файлов, {before.Bytes} байт", ct);
        await AwaitFileAsync(folder, "delivered", ct);
        var files = await world.PhotosAsync();
        Assert.Equal(2, files.Count);
        Assert.Single(files.Select(photo => photo.LineId).Distinct());
        Assert.All(files, photo => Assert.Equal(LinePhotoState.Stored, photo.State));
        var after = await SizeAsync(host);
        Assert.Equal(4, after.Count);
        Assert.True(after.Bytes > before.Bytes);
        await File.WriteAllTextAsync(Path.Combine(folder, "verified"), $"{after.Count} файлов, {after.Bytes} байт", ct);
    }

    private static async Task<(int Count, long Bytes)> SizeAsync(Mob09LiveHost host)
    {
        using var scope = host.Services.CreateScope();
        var estimate = await scope.ServiceProvider.GetRequiredService<BackupService>().EstimateSizeAsync(long.MaxValue, BackupScope.Full);
        var work = Assert.Single(estimate.Variant.Modules, module => module.Code == WorkModule.ModuleCode);
        return (work.Count, work.Bytes);
    }

    internal static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    internal static async Task<string> AwaitFileAsync(string folder, string name, CancellationToken ct)
    {
        var path = Path.Combine(folder, name);
        while (!File.Exists(path)) await Task.Delay(250, ct);
        return (await File.ReadAllTextAsync(path, ct)).Trim();
    }
}

internal sealed class Mob09LiveHost : AssignmentHost
{
    protected override string DatabaseSuffix => "mob09_live";
    protected override bool UseProductionBlobStorage => true;

    internal Mob09LiveHost() => UseKestrel(options => options.ListenAnyIP(0));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        var settings = new Dictionary<string, string?>
        {
            ["BlobStorage:Endpoint"] = ReadSetting("ENDPOINT"),
            ["BlobStorage:AccessKey"] = ReadSetting("KEY"),
            ["BlobStorage:SecretKey"] = ReadSetting("SECRET"),
            ["BlobStorage:Bucket"] = ReadSetting("BUCKET"),
            ["BlobStorage:UseSSL"] = "false",
        };
        if (!settings["BlobStorage:Bucket"]!.StartsWith("mob09-", StringComparison.Ordinal))
            throw new InvalidOperationException("Прогон требует отдельный бакет с префиксом mob09-.");
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
    }

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.BaseAddress = new UriBuilder(client.BaseAddress!) { Host = "127.0.0.1" }.Uri;
    }

    private static string ReadSetting(string name) => Environment.GetEnvironmentVariable($"BHS_MOB09_GARAGE_{name}")
        ?? throw new InvalidOperationException($"Нужна настройка тестового Garage {name}.");
}
