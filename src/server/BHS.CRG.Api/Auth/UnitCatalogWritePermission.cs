using BHS.CRG.Application.Documents;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Auth;

internal sealed class UnitCatalogWritePermission(IHttpContextAccessor http, IUserPermissions permissions)
    : IUnitCatalogWritePermission
{
    public async Task<bool> IsGrantedAsync(CancellationToken ct)
    {
        // Вне запроса работают внутренние команды ядра (например, подготовка и восстановление данных).
        if (http.HttpContext is not { } request) return true;
        return (await permissions.ForAsync(request.User, ct)).Contains(CorePermissions.UnitsEdit);
    }
}
