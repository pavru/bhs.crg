using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Api.Modules.Ports;

/// <summary>
/// Типы ядра для модуля: идентификатор по коду (задача C1 этапа 2, issue #1076).
///
/// <para>Прямым чтением набора, а не через MediatR — в отличие от
/// <see cref="ModuleCatalogPort" />, и разница здесь по существу. У справочников есть обработчики, в
/// которых завтра появится то, что модулю обязательно тоже; у «найди тип по коду» обработчика нет
/// вовсе, и заводить его ради порта значило бы завести второй путь чтения типов — а типы читают
/// напрямую девять мест ядра, и десятое ничего не добавит.</para>
///
/// <para>⚠️ Ищем по КОДУ, а не по имени: имя администратор переименовывает («Счёт на оплату» → «Счёт
/// поставщика»), а код постоянен — им же адресуются печатные блоки (ТЗ TYPE-6).</para>
/// </summary>
public sealed class ModuleTypesPort(IRepository<DocumentType> types, ModuleRegistry modules,
    IDocumentTypeCapabilities capabilities) : IModuleTypes
{
    public async Task<Guid?> FindAsync(string code, CancellationToken ct = default)
    {
        var type = (await types.FindAsync(t => t.Code == code, ct)).SingleOrDefault();
        if (type is null) return null;

        var declaringModules = modules.Enabled.Where(module => module.RecordTypes.Any(spec =>
            string.Equals(spec.Code, code, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (declaringModules.Length > 0 && (!capabilities.IsSystemManaged(type)
            || !declaringModules.Any(module => string.Equals(module.Code, type.Module, StringComparison.OrdinalIgnoreCase))))
            return null;
        return type.Id;
    }
}
