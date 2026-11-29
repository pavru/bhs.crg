using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Settings;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Work;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed class Mob07LocalStandFactAttribute : FactAttribute
{
    public Mob07LocalStandFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BHS_MOB07_STAND")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BHS_MOB07_PFX")))
            Skip = "Выделенный стенд для Android-приёмки запускается вручную.";
    }
}

public sealed class Mob07LocalStandTests
{
    [Mob07LocalStandFact]
    public async Task HostRealServersUntilAcceptanceFinishes()
    {
        var folder = Environment.GetEnvironmentVariable("BHS_MOB07_STAND")!;
        var certificateFile = Environment.GetEnvironmentVariable("BHS_MOB07_PFX")!;
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificateFile, "bhs-test-only");
        await using var source = new Mob07StandHost("mob07_alpha", certificate);
        await using var fork = new Mob07StandHost("mob07_beta", certificate);
        await using var moved = new Mob07StandHost("mob07_moved", certificate);
        await source.InitializeAsync();
        await fork.InitializeAsync();
        await moved.InitializeAsync();
        var sourceWorld = new AssignmentWorld(source);
        await sourceWorld.ResetAsync();
        await new AssignmentWorld(fork).ResetAsync();
        await new AssignmentWorld(moved).ResetAsync();
        var directory = await sourceWorld.DirectoryAsync();
        var employee = await sourceWorld.EmployeeAsync(directory, "Монтажник MOB‑07");
        var other = await sourceWorld.EmployeeAsync(directory, "Второй монтажник");
        using (var scope = source.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<IAppSettingsStore>();
            await settings.SetAsync(AppSettingKeys.ProductName, "MOB-07 Альфа");
            var service = scope.ServiceProvider.GetRequiredService<BackupService>();
            await using var full = (await service.ExportAsync(BackupScope.Full)).ZipStream;
            using var betaScope = fork.Services.CreateScope();
            var beta = betaScope.ServiceProvider.GetRequiredService<BackupService>();
            Assert.True((await beta.ImportAsync(full)).Success);
            var betaIdentity = betaScope.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
            await betaIdentity.ForkAsync((await betaIdentity.ReadAsync(default)).Version, default);
            await betaScope.ServiceProvider.GetRequiredService<IAppSettingsStore>()
                .SetAsync(AppSettingKeys.ProductName, "MOB-07 Бета");
            full.Position = 0;
            using var movedScope = moved.Services.CreateScope();
            var destination = movedScope.ServiceProvider.GetRequiredService<BackupService>();
            var identity = movedScope.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
            var restored = await destination.ImportAsync(full, continueAtVersion: (await identity.ReadAsync(default)).Version);
            Assert.True(restored.Success, string.Join('\n', restored.Warnings));
        }
        var pin = "sha256/" + Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
        var fixtures = new List<object>();
        for (var i = 0; i < 3; i++)
            fixtures.Add(new
            {
                alpha = await InviteAsync(source, employee, pin),
                beta = await InviteAsync(fork, employee, null),
                otherEmployee = await InviteAsync(source, other, pin),
                renewed = await InviteAsync(source, employee, pin),
                moved = await InviteAsync(moved, employee, pin),
            });
        var tmp = Path.Combine(folder, "fixtures.tmp");
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(fixtures));
        File.Move(tmp, Path.Combine(folder, "fixtures.json"), overwrite: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        while (!File.Exists(Path.Combine(folder, "stop")))
            await Task.Delay(500, timeout.Token);
    }

    private static async Task<JsonElement> InviteAsync(Mob07StandHost host, Guid employee, string? keyFingerprint)
    {
        var (_, client) = await new AssignmentWorld(host).UserAsync("MOB-07", WorkModule.DevicesManage, WorkModule.SitesAll);
        using var manager = client;
        var transport = keyFingerprint is null ? "http" : "https-pinned";
        using var reply = await manager.PostAsJsonAsync($"/api/work/devices/employees/{employee}/invitations",
            new { serverUrl = host.Address(keyFingerprint is not null), transport, keyFingerprint });
        reply.EnsureSuccessStatusCode();
        return await AssignmentWorld.JsonAsync(reply);
    }
}

public sealed class Mob07StandHost : AssignmentHost
{
    protected override string DatabaseSuffix { get; }

    public Mob07StandHost(string suffix, X509Certificate2 certificate)
    {
        DatabaseSuffix = suffix;
        ModuleTime = DateTimeOffset.UtcNow;
        UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate));
        });
    }

    public string Address(bool tls) => Services.GetRequiredService<IServer>().Features
        .Get<IServerAddressesFeature>()!.Addresses.Single(address => address.StartsWith(tls ? "https:" : "http:"));

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        if (client.BaseAddress?.Scheme == "https") client.BaseAddress = new Uri(Address(false));
    }
}
