using System.Data.Common;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Work;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed class WorkCatalogRestoreHost : ModuleOnlyHost
{
    private readonly bool workEnabled = true;

    public WorkCatalogRestoreHost() { }

    internal WorkCatalogRestoreHost(bool workEnabled) => this.workEnabled = workEnabled;

    internal EditBeforeTypeDelete BeforeTypeDelete { get; } = new();
    protected override string ModuleCode => workEnabled ? WorkModule.ModuleCode : "id";
    protected override string DatabaseSuffix => "unfworkrestore";
    protected override bool UseConnectionPooling => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(BeforeTypeDelete));
        });
    }

    internal sealed class EditBeforeTypeDelete : DbCommandInterceptor
    {
        public Guid TypeId { get; set; }
        public Func<CancellationToken, Task>? BeforeLock { get; set; }
        public Func<CancellationToken, Task>? AfterHolderCheck { get; set; }
        public Func<CancellationToken, Task>? BeforeReferenceLock { get; set; }
        public Func<CancellationToken, Task>? AfterTypeLocks { get; set; }
        public Func<CancellationToken, Task>? BeforeProjectionUpdate { get; set; }
        public Func<CancellationToken, Task>? BeforeCatalogInsert { get; set; }
        public (string SqlPrefix, Func<CancellationToken, Task> Write)? AfterRestoreGate { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await BeforeTypeRemovalAsync(command, cancellationToken);
            if (BeforeCatalogInsert is { } beforeInsert
                && command.CommandText.StartsWith("INSERT INTO domain_objects", StringComparison.Ordinal))
            {
                BeforeCatalogInsert = null;
                await beforeInsert(cancellationToken);
            }
            if (BeforeProjectionUpdate is { } beforeUpdate
                && command.CommandText.StartsWith("UPDATE document_types", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, TypeId)))
            {
                BeforeProjectionUpdate = null;
                await beforeUpdate(cancellationToken);
            }
            if (BeforeReferenceLock is { } write
                && command.CommandText.Contains("pg_try_advisory_xact_lock_shared(", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, TypeId)))
            {
                BeforeReferenceLock = null;
                await write(cancellationToken);
            }
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, TypeId))) return result;
            if (BeforeLock is { } beforeLock
                && command.CommandText.StartsWith("SELECT pg_advisory_xact_lock(", StringComparison.Ordinal))
            {
                BeforeLock = null;
                await beforeLock(cancellationToken);
            }
            await BeforeTypeRemovalAsync(command, cancellationToken);
            return result;
        }

        private async Task BeforeTypeRemovalAsync(DbCommand command, CancellationToken ct)
        {
            if (AfterHolderCheck is { } edit
                && command.CommandText.StartsWith("DELETE FROM document_types", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, TypeId)))
            {
                AfterHolderCheck = null;
                await edit(ct);
            }
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (AfterTypeLocks is { } afterTypeLocks
                && command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, AdvisoryLockKeys.WorkTypeGroups)))
            {
                AfterTypeLocks = null;
                await afterTypeLocks(cancellationToken);
            }
            if (AfterRestoreGate is { } gate && command.CommandText.StartsWith(gate.SqlPrefix, StringComparison.Ordinal))
            {
                AfterRestoreGate = null;
                await gate.Write(cancellationToken);
            }
            return result;
        }
    }
}
