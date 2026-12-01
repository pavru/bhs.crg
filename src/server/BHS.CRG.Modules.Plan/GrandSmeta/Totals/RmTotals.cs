using System.Xml.Linq;

namespace BHS.CRG.Modules.Plan.GrandSmeta.Totals;

/// <summary>Профиль РМ из Plan-34. Денежная арифметика совпадает с ресурсной ветвью РИМ,
/// но применимость настроек и обязательность исходных данных РМ проверяются отдельно.</summary>
internal sealed class RmTotals(XElement root) : RimTotals(root, allWorksByDefault: true)
{
    private const string ProgramVersion = "16.3.2.60465";
    private const string TemplateSuffix = " метод расчета(Методики 421(в ред.557, 55, 30 и 42), 812(в ред.636 и 611), 774(в ред.317))";
    private const string ResourceTemplate = "РЖ. Ресурсный" + TemplateSuffix;
    private const string ResourceIndexTemplate = "РЖ. Ресурсно-индексный" + TemplateSuffix;
    private static readonly HashSet<string> ParameterAttributes =
    [
        "PropsConfigName", "PropsConfigNameModified", "BaseCalcVrs", "BasePrices", "Options", "Mode2020Order",
        "MatRoundMode", "BlockRoundMode", "MultKPosCalcMode", "MatDigits", "PosKDigits", "TzDigits",
        "FirstItogItem", "ItogExpandTo", "ItogOptions", "TempZone", "TsnTempZone",
    ];

    public static bool IsResourceTemplate(XElement root) => Template(root) == ResourceTemplate;
    public static bool IsResourceIndexTemplate(XElement root) => Template(root) == ResourceIndexTemplate;

    private static string? Template(XElement root) => root.Element("Parameters")?.Text("PropsConfigName");

    public static string? Unsupported(XElement root)
    {
        var parameters = root.Element("Parameters");
        if (parameters is null || parameters.Text("PropsConfigName") != ResourceTemplate)
            return "не подтверждён шаблон расчёта PropsConfigName";
        if (root.Text("ProgramVersion") != ProgramVersion)
            return $"версия программы {root.Text("ProgramVersion")}";
        if (parameters.Text("PropsConfigNameModified") is not (null or "No"))
            return "настройки шаблона изменены (PropsConfigNameModified)";
        if (parameters.Text("Mode2020Order") != "2026" || parameters.Text("BaseCalcVrs") != "Vr2001")
            return "параметры Mode2020Order или BaseCalcVrs";
        if (parameters.Attributes().FirstOrDefault(a => !ParameterAttributes.Contains(a.Name.LocalName)) is { } attribute)
            return $"параметр {attribute.Name.LocalName}";
        if (root.Element("Indexes") is not { HasElements: false } indexes || indexes.Text("IndexesMode") != "None"
            || indexes.Text("IndexesLinkMode") != "Default" || LocalEstimateReader.HasResourceIndexes(root)
            || indexes.Attributes().Any(a => a.Name.LocalName is not ("IndexesMode" or "IndexesLinkMode"))
            || root.Descendants().Any(e => e.HasOption("ResIndexMissing")))
            return "параметры или признаки индексации";
        if (parameters.Elements().FirstOrDefault(e => e.Name.LocalName is not ("CommonNK" or "CommonPK" or "MtsnNPZpm")
            || e.HasElements || e.Attributes().Any(a => a.Name.LocalName != "ActiveItems" || a.Value != "Vk Ck Mk")) is { } extra)
            return $"параметр {extra.Name.LocalName}";
        if (root.Elements().FirstOrDefault(e => e.Name.LocalName is "RegionalK" or "TerZoneK"
            && (e.HasElements || e.Attributes().Any(a => a.Name.LocalName is not ("Options" or "Caption")))) is { } zone)
            return $"параметр {zone.Name.LocalName}";
        if (root.Elements("Koefficients").Elements("K").Where(k => !k.HasOption("Disabled")).Any(k =>
                k.Text("AllVidRabs") is not (null or "Yes") || k.Text("AllChapters") is not (null or "Yes")))
            return "выборочный коэффициент документа";
        return null;
    }

    protected override void ValidateCoefficients(IReadOnlyList<XElement> applied)
    {
        foreach (var k in applied)
        {
            var global = k.Parent?.Parent?.Name == "Document";
            var supported = global
                ? OptionsMatch(k, "InPos Base Curr EmAll MatQty EmQty OzpTz ZpmTz AddOn10") && k.Text("Level") == "10"
                    && k.Number("Value_OZ") is not null && k.Number("Value_EM") is not null
                : OptionsMatch(k, "Base Curr OzpTz") && k.Text("Level") is "1" or "2"
                    && k.Number("Value_OZ") is not null && k.Number("Value_EM") is null;
            if (!supported || k.Number("Value_PZ") is not null || k.Number("Value_ZM") is not null
                || (k.Number("Value_MT") ?? 1m) != 1m)
                throw new GrandSmetaFormatException($"коэффициент «{k.Text("Code")}» вне профиля досчёта РМ");
        }
    }

    protected override decimal Total(XElement position, XElement? vidRab, Factors factors, decimal quantity)
    {
        var volume = position.Element("Quantity");
        Required(volume, "Result", "Quantity");
        if ((volume!.Number("Precision") ?? 7m) != 7m)
            throw new GrandSmetaFormatException("точность объёма Quantity/@Precision вне профиля РМ");
        ExactQuantity(quantity, "объём позиции");
        ExactQuantity(factors.Oz, "итоговый множитель к ОТ");
        ExactQuantity(factors.Em, "итоговый множитель к ЭМ");
        if (position.Text("BaseCalcMode") is not (null or "Asdoc"))
            throw new GrandSmetaFormatException("настройка позиции BaseCalcMode вне профиля РМ");
        if (position.Text("Options") is not (null or "Inactive" or "NotInNB" or "NotInNB Inactive" or "Inactive NotInNB"))
            throw new GrandSmetaFormatException("опции позиции вне профиля РМ");
        if (position.Elements().FirstOrDefault(e => e.Name.LocalName is not
            ("Quantity" or "Koefficients" or "WorksList" or "PriceCurr" or "Resources" or "MarketAnalysisDocLink")) is { } element)
            throw new GrandSmetaFormatException($"элемент позиции {element.Name.LocalName} вне профиля РМ");

        if (position.Element("Resources") is { } resources)
            ValidateWork(position, vidRab, factors, quantity, resources);
        else
            ValidateMaterial(position);
        return base.Total(position, vidRab, factors, quantity);
    }

    private static void ValidateWork(XElement position, XElement? vidRab, Factors factors, decimal quantity, XElement resources)
    {
        if (vidRab is null)
            throw new GrandSmetaFormatException("у позиции не указан вид работ Vr2001");
        foreach (var (rate, reduction) in new[] { ("NaclCurr", "NKR"), ("PlanCurr", "PKR") })
        {
            Required(vidRab, rate, "Vid_Rab");
            if ((vidRab.Number(reduction) ?? 1m) != 1m || (position.Number(reduction) ?? 1m) != 1m)
                throw new GrandSmetaFormatException($"понижающий коэффициент {reduction} вне профиля РМ");
        }
        if (position.Element("PriceCurr") is not null || position.Element("MarketAnalysisDocLink") is not null)
            throw new GrandSmetaFormatException("у работы одновременно заданы ресурсы и собственная цена");

        var counted = resources.Elements().Where(Counted).ToList();
        if (counted.All(r => r.Name == "Tzm"))
            throw new GrandSmetaFormatException("у работы нет учитываемых ресурсов");
        foreach (var r in counted)
            ValidateResource(r, factors, quantity);
    }

    private static void ValidateResource(XElement resource, Factors factors, decimal quantity)
    {
        var kind = resource.Name.LocalName;
        var place = $"ресурс {kind} «{resource.Text("Code")}»";
        if (resource.Text("Options") is not null || resource.Text("Attribs") is not null
            || resource.Elements().Any(e => e.Name.LocalName is not ("PriceBase" or "PriceCurr" or "Tzm2022")))
            throw new GrandSmetaFormatException($"{place}: настройки вне профиля РМ");
        if (kind == "Tzm" && !resource.HasElements) return; // Строка нормы без цены; ОТм берётся из Tzm2022 машины.
        var factor = kind switch
        {
            "Tzr" => factors.Oz,
            "Mch" => factors.Em,
            "Mat" => factors.Mt,
            _ => throw new GrandSmetaFormatException($"{place}: вид ресурса вне профиля РМ"),
        };
        var price = resource.Element("PriceCurr");
        Required(price, "Value", $"{place}/PriceCurr");
        if (price!.HasElements || price.Attributes().Any(a => a.Name.LocalName is not ("Value" or "Comment")
            && (kind != "Mch" || a.Name.LocalName != "ZM")))
            throw new GrandSmetaFormatException($"{place}: состав PriceCurr вне профиля РМ");
        var amount = Required(resource, "Quantity", place) * quantity;
        ExactQuantity(amount, place);
        ExactQuantity(amount * factor, place);
        if (kind == "Mch" && resource.Element("Tzm2022") is { } labor)
        {
            var norm = Required(labor, "Quantity", $"{place}/Tzm2022");
            Required(labor, "Price", $"{place}/Tzm2022");
            ExactQuantity(amount * factor * norm, $"{place}/Tzm2022");
        }
        else if (kind == "Mch" && (price.Number("ZM") ?? 0m) != 0m)
            throw new GrandSmetaFormatException($"{place}: отсутствует Tzm2022 для учёта ОТм");
    }

    private static void ValidateMaterial(XElement position)
    {
        var price = position.Element("PriceCurr");
        if (position.Text("PriceLevel") != "Curr" || position.Element("MarketAnalysisDocLink") is null
            || (position.Number("AuxMat") ?? 0m) != 0m)
            throw new GrandSmetaFormatException("форма самостоятельной материальной позиции вне профиля РМ");
        Required(price, "MT", "PriceCurr");
        if (price!.HasElements || price.Attributes().Any(a => a.Name.LocalName is not ("MT" or "Comment")))
            throw new GrandSmetaFormatException("состав PriceCurr самостоятельного материала вне профиля РМ");
    }

    private static bool OptionsMatch(XElement element, string expected) =>
        expected.Split(' ').ToHashSet().SetEquals(element.Text("Options")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? []);

    private static decimal Required(XElement? element, string attribute, string place) =>
        element?.Number(attribute) ?? throw new GrandSmetaFormatException($"{place}: не задан {attribute}");

    private static void ExactQuantity(decimal value, string place)
    {
        if (value != GrandSmetaXml.Round(value, 7))
            throw new GrandSmetaFormatException($"{place}: расчёт требует промежуточного округления до семи знаков");
    }
}
