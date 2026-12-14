using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Support;

/// <summary>
/// Общая опора инвентаризации адресов (ТЗ AUTH-9): что считать адресом, что считать воротами и какие
/// права уже стоят на дверях.
///
/// <para>Вынесено из <see cref="Integration.EndpointGateInventoryTests" />, когда инвентаризовать
/// понадобилось ВТОРОЙ хост — установку с другим составом модулей (issue #1068). Своя копия этих
/// пяти правил у второго сторожа означала бы, что «ворота» у них разойдутся молча: тот же урок, что
/// с четырьмя копиями охвата исходников клиента (ревью PR #1067). Корзины исключений здесь НЕ
/// живут — они у каждого сторожа свои, потому что и решения в них разные.</para>
/// </summary>
internal static class EndpointInventory
{
    /// <summary>
    /// Адреса живого приложения.
    ///
    /// <paramref name="includeRefusals" /> — брать ли отказы выключенных модулей
    /// (<see cref="DisabledModuleEndpoint" />). По умолчанию НЕ брать: за отказом нет ни данных, ни
    /// служб, он отвечает 501 «модуль не подключён» и анонимен намеренно (ТЗ OVW-10, AUTH-15,
    /// AUTH-19), а сторож у него свой. Записью в корзине путей это выразить нельзя: строку
    /// «/api/costs» пришлось бы завести при появлении модуля (её забудут) и убрать при его включении
    /// — у включённого модуля этих адресов нет вовсе, и запись, оставшись, стала бы ложной.
    ///
    /// ⚠️ Исключение обязано быть проверяемым, иначе оно дыра: что пометка стоит только на отказах
    /// выключенного модуля, сверяет <c>Refusal_endpoints_are_refusals_of_disabled_modules</c>.
    /// </summary>
    internal static IReadOnlyList<RouteEndpoint> Routes(IServiceProvider services, bool includeRefusals = false) =>
        [.. services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => includeRefusals || e.Metadata.GetMetadata<DisabledModuleEndpoint>() is null)];

    /// <summary>Ворота учитываются только там, где адрес не отменяет их явным анонимным доступом.</summary>
    internal static bool IsGated(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null &&
        (endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a =>
            a.Policy is { } p &&
            (p.StartsWith(AppPolicies.PermissionPrefix, StringComparison.OrdinalIgnoreCase)
             || p.StartsWith(AppPolicies.ModulePrefix, StringComparison.OrdinalIgnoreCase)
             || (p == BHS.CRG.Modules.Work.Devices.FieldReportEndpoints.DevicePolicy && endpoint is RouteEndpoint route
                 && IsFieldDeviceRoute(Route(route)))))
        || endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>().Any(p =>
            p.Requirements.OfType<PermissionRequirement>().Any(r => r.Codes.Count == 0)));

    private static bool IsFieldDeviceRoute(string route) =>
        Matches(route, BHS.CRG.Modules.Work.Devices.FieldReportEndpoints.Path)
        || Matches(route, "/api/field/v1/nonproject")
        || Matches(route, BHS.CRG.Modules.Work.Devices.FieldReportEndpoints.AssignmentPath)
        || route == "/api/field/v1" + BHS.CRG.Modules.Work.DailyAssignments.FieldDailyAssignments.Path
        || route == "/api/field/v1" + BHS.CRG.Modules.Work.Devices.FieldReferences.Path
        || route == "/api/field/v1" + BHS.CRG.Modules.Work.Devices.FieldObservationEndpoints.Path;

    /// <summary>
    /// Права, которые стоят хотя бы на одной двери. Право из «любого из» (<c>perm:а|б</c>) — тоже:
    /// оно открывает дверь своему носителю, как и одиночное.
    /// </summary>
    internal static HashSet<string> GatingPermissions(IEnumerable<RouteEndpoint> routes) =>
        routes
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is null)
            .SelectMany(e => e.Metadata.GetOrderedMetadata<IAuthorizeData>())
            .SelectMany(a => AppPolicies.PermissionCodes(a.Policy) ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string Route(RouteEndpoint endpoint) =>
        "/" + (endpoint.RoutePattern.RawText ?? string.Empty).Trim('/');

    /// <summary>Совпадение по границе сегмента: <c>/api/plans</c> не накрывает <c>/api/plans-archive</c>.</summary>
    internal static bool Matches(string route, string prefix) =>
        route.Equals(prefix, StringComparison.OrdinalIgnoreCase)
        || route.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    internal static string Verbs(Endpoint endpoint) =>
        string.Join(",", endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]);
}
