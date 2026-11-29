using System.Net;
using System.Text.Json;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldDeviceSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstanceIdentity_migration_keeps_old_grants_only_before_explicit_fork(bool forkFirst)
    {
        var (employee, manager, _) = await SetupAsync();
        using var office = manager;
        using var phone = host.CreateClient();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlRawAsync("""UPDATE public.instance_identity SET "Version" = 1""");
        }
        var pending = await InviteAsync(office, employee);
        var initial = await ConnectAsync(office, phone, employee);
        using var rotated = await RefreshAsync(phone, initial.RefreshToken);
        var current = await CredentialsAsync(rotated);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("BHS.CRG.Field.RefreshResponse.v1");
            var oldReply = JsonSerializer.Serialize(new
            {
                current.DeviceId, current.EmployeeId, current.AccessToken, current.RefreshToken, current.ExpiresAt,
            });
            await db.DeviceSessions.Where(session => session.Id == initial.DeviceId)
                .ExecuteUpdateAsync(set => set.SetProperty(session => session.ProtectedRotationResponse, protector.Protect(oldReply)));
            var previous = db.Database.GetMigrations().Reverse()
                .SkipWhile(migration => !migration.EndsWith("_DeviceInstanceIdentity", StringComparison.Ordinal)).Skip(1).First();
            await db.GetService<IMigrator>().MigrateAsync(previous);
            if (forkFirst)
                await scope.ServiceProvider.GetRequiredService<InstanceIdentityStore>().ForkAsync(1, default);
            await db.Database.MigrateAsync();
            await DeviceIdentityUpgrade.CompleteAsync(db, scope.ServiceProvider.GetRequiredService<IModuleInstanceIdentity>(), default);
        }

        if (forkFirst)
        {
            await AssertForeignCredentialsAsync(phone, pending, initial, current);
            Assert.False((await AuthenticateAsync(current.AccessToken)).Result.Succeeded);
            return;
        }

        Assert.True((await AuthenticateAsync(current.AccessToken)).Result.Succeeded);
        using var replayed = await RefreshAsync(phone, initial.RefreshToken);
        Assert.Equal(current, await CredentialsAsync(replayed));
        using var pendingJoined = await JoinAsync(phone, pending);
        Assert.Equal(current.InstanceId, (await CredentialsAsync(pendingJoined)).InstanceId);
        using var refreshedAgain = await RefreshAsync(phone, current.RefreshToken);
        Assert.Equal(current.InstanceId, (await CredentialsAsync(refreshedAgain)).InstanceId);
        using var superseded = await RefreshAsync(phone, initial.RefreshToken);
        await ReasonAsync(superseded, HttpStatusCode.Unauthorized, "invalid-session");
    }
}
