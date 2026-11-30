using System.Globalization;
using System.Text.Json;
using BHS.CRG.Modules.Plan.Data;

namespace BHS.CRG.Modules.Plan.Offers;

/// <summary>Метаданные КП для общего журнала. Значения финансовых полей остаются в Plan.</summary>
internal static class OfferAuditMetadata
{
    private const string Prefix = "КП v1";

    internal static string FromEstimate(int version, int revision, int rows) =>
        Text($"{Prefix}; версия {version}; смета, редакция {revision}; строк {rows}");

    internal static string FromPriceList(int version, DateOnly date, int rows) =>
        Text($"{Prefix}; версия {version}; прайс-лист, цены на {date:dd.MM.yyyy}; строк {rows}");

    internal static string Repriced(int version, DateOnly date, int rows) =>
        Text($"{Prefix}; версия {version}; цены на {date:dd.MM.yyyy}; изменено строк: {rows}");

    internal static string Deleted(int version, bool fromEstimate, int rows)
    {
        var source = fromEstimate ? "смета" : "прайс-лист";
        return Text($"{Prefix}; версия {version}; черновик; основание: {source}; строк {rows}");
    }

    internal static string BeforeEdit(int version) => Text($"{Prefix}; версия {version}; до правки");

    internal static string HeaderChanged(Offer offer, DateOnly date, Guid? customerId,
        OfferVatMode vatMode, decimal? vatRate, JsonElement customer)
    {
        var fields = new List<string>();
        if (offer.Date != date) fields.Add("дата");
        if (offer.CustomerId != customerId) fields.Add("заказчик");
        if (offer.VatMode != vatMode) fields.Add("режим НДС");
        if (offer.VatRate != vatRate) fields.Add("ставка НДС");
        if (!JsonElement.DeepEquals(OfferRequisites.Customer(offer), customer)) fields.Add("реквизиты");
        return Text($"{Prefix}; версия {offer.CurrentVersion}; изменены поля: {Fields(fields)}");
    }

    internal static string MarkupsChanged(int version, bool offer, bool sections, bool lines, int rows)
    {
        var levels = new List<string>();
        if (offer) levels.Add("КП");
        if (sections) levels.Add("разделы");
        if (lines) levels.Add("строки");
        return Text($"{Prefix}; версия {version}; уровни наценки: {Fields(levels)}; изменено строк: {rows}");
    }

    private static string Fields(List<string> fields) => fields.Count == 0 ? "нет" : string.Join(", ", fields);

    private static string Text(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
