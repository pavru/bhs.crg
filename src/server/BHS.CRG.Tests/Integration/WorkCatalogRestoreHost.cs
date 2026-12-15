using System.Data.Common;
using BHS.CRG.Modules.Work;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed class WorkCatalogRestoreHost(string moduleCode = WorkModule.ModuleCode) : ModuleOnlyHost
{
    internal EditBeforeTypeDelete BeforeTypeDelete { get; } = new();
    protected override string ModuleCode => moduleCode;
    protected override string DatabaseSuffix => "unfworkrestore";
    protected override bool UseConnectionPooling => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(BeforeTypeDelete)));
    }

    internal sealed class EditBeforeTypeDelete : DbCommandInterceptor
    {
        public Guid TypeId { get; set; }
        public Func<CancellationToken, Task>? BeforeLock { get; set; }
        public Func<CancellationToken, Task>? Edit { get; set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, TypeId))) return result;
            if (BeforeLock is { } beforeLock && command.CommandText.StartsWith("SELECT pg_advisory_xact_lock(", StringComparison.Ordinal))
            {
                BeforeLock = null;
                await beforeLock(cancellationToken);
            }
            if (Edit is { } edit && command.CommandText.StartsWith("DELETE FROM document_types", StringComparison.Ordinal))
            {
                Edit = null;
                await edit(cancellationToken);
            }
            return result;
        }
    }
}
