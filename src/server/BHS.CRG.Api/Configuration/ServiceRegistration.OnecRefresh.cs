using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Jobs;

namespace BHS.CRG.Api.Configuration;

internal static class OnecRefreshRegistration
{
    internal static IServiceCollection AddOnecRefresh(this IServiceCollection services)
    {
        services.AddScoped<JobService>();
        services.AddScoped<OnecRefreshService>();
        services.AddScoped<OnecRefreshWorker>();
        services.AddSingleton<IOnecRefreshAccess, OnecNomenclatureAccess>();
        services.AddScoped<OnecRefreshRecovery>();
        services.AddHostedService<OnecRefreshRecoveryLoop>();
        return services;
    }
}
