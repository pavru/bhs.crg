using System.Data.Common;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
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
    private readonly bool restoreCatalogDefinitions;
    private readonly bool workEnabled = true;

    public WorkCatalogRestoreHost() { }

    internal WorkCatalogRestoreHost(bool restoreCatalogDefinitions, bool workEnabled = true)
    {
        this.restoreCatalogDefinitions = restoreCatalogDefinitions;
        this.workEnabled = workEnabled;
    }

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
            if (restoreCatalogDefinitions)
                services.AddScoped<IRestoreAftercare>(provider =>
                    ActivatorUtilities.CreateInstance<ModuleTypesRestoreAftercare>(provider, true));
        });
    }

    internal sealed class EditBeforeTypeDelete : DbCommandInterceptor
    {
        public Guid TypeId { get; set; }
        public Func<CancellationToken, Task>? BeforeLock { get; set; }
        public Func<CancellationToken, Task>? AfterHolderCheck { get; set; }
        public Func<CancellationToken, Task>? BeforeReferenceLock { get; set; }
        public (string SqlPrefix, Func<CancellationToken, Task> Write)? AfterRestoreGate { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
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
            if (AfterHolderCheck is { } edit
                && command.CommandText.StartsWith("DELETE FROM document_types", StringComparison.Ordinal))
            {
                AfterHolderCheck = null;
                await edit(cancellationToken);
            }
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (AfterRestoreGate is { } gate && command.CommandText.StartsWith(gate.SqlPrefix, StringComparison.Ordinal))
            {
                AfterRestoreGate = null;
                await gate.Write(cancellationToken);
            }
            return result;
        }
    }
}
