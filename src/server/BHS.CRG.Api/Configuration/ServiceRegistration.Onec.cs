using BHS.CRG.Infrastructure.Onec;

namespace BHS.CRG.Api.Configuration;

internal static class OnecODataServiceRegistration
{
    internal static void AddOnecOData(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("OnecOData").Get<OnecODataOptions>() ?? new();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<OnecPasswordProtector>();
        builder.Services.AddSingleton<OnecSourceResolver>();
        builder.Services.AddSingleton<OnecNomenclatureReader>();
        builder.Services.AddHttpClient(OnecSourceResolver.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .UseSocketsHttpHandler((handler, services) =>
                services.GetRequiredService<OnecSourceResolver>().ConfigureHandler(handler));
    }
}
