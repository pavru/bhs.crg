using System.Xml.Linq;
using System.Globalization;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan.GrandSmeta;
using static BHS.CRG.Tests.Plan.GrandSmetaSamples;

namespace BHS.CRG.Tests.Plan;

/// <summary>
/// Досчёт итога ЛСР, сохранённой без итогов (change <c>plan-05-grand-smeta-reader</c>, группа 3, ТЗ PLAN-8): на
/// парах владельца «с итогом / без итогов» (4 БИМ, 2 РИМ, 1 РМ) досчитанный итог каждой позиции равен итогу программы
/// до копейки; метод или опция вне закрытого перечня — отказ с названием, а не догадка.
/// </summary>
public class GrandSmetaTotalsTests
{
    public static TheoryData<string, string> Pairs
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (noTotals, withTotals) in GrandSmetaSamples.Pairs) data.Add(noTotals, withTotals);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Досчитанный_итог_каждой_позиции_равен_итогу_программы(string noTotals, string withTotals)
    {
        var computed = LocalEstimateReader.Read(GrandSmetaSamples.Open(noTotals));
        var program = LocalEstimateReader.Read(GrandSmetaSamples.Open(withTotals));

        Assert.Empty(computed.Unparsed);
        Assert.Equal(program.Method, computed.Method);
        Assert.Equal(program.PositionsInFile, computed.PositionsInFile);
        var expected = program.Positions.ToDictionary(Key);
        foreach (var p in computed.Positions)
        {
            var want = expected[Key(p)];
            Assert.Equal((Key(p), want.Total), (Key(p), p.Total));
            Assert.Equal((Key(p), want.Labor ?? 0m), (Key(p), p.Labor));
            // Тот же набор; порядок у программы свой и из файла не выводится
            Assert.Equal(want.Coefficients.Select(c => c.Code).Order(), p.Coefficients.Select(c => c.Code).Order());
            Assert.Equal(want.Materials.Select(m => m.Quantity), p.Materials.Select(m => m.Quantity));
            Assert.Equal(want.UnitPrice, p.UnitPrice);
        }

        Assert.Equal(program.Chapters.Select(c => c.Total), computed.Chapters.Select(c => c.Total));
        // Нулевые затраты труда раздела (одни строки ресурсов) программа не пишет вовсе
        Assert.Equal(program.Chapters.Select(c => (decimal?)(c.Labor ?? 0m)), computed.Chapters.Select(c => c.Labor));
        Assert.Equal(program.Totals.Total, computed.Totals.Total);
        Assert.Equal(program.Totals.Labor ?? 0m, computed.Totals.Labor);
    }

    /// <summary>Итог, записанный программой, не пересчитывается (PLAN-8): источник — «программа»; досчитанный —
    /// «посчитано системой», и «ВСЕГО по смете» с лимитированными затратами у него нет: их система не досчитывает.</summary>
    [Theory]
    [MemberData(nameof(Pairs))]
    public void Источник_итога_программа_или_посчитано_системой(string noTotals, string withTotals)
    {
        var computed = LocalEstimateReader.Read(GrandSmetaSamples.Open(noTotals));
        var program = LocalEstimateReader.Read(GrandSmetaSamples.Open(withTotals));

        Assert.All(computed.Positions, p => Assert.Equal(TotalSource.ComputedBySystem, p.TotalSource));
        Assert.All(computed.Positions, p => Assert.Null(p.TotalBase));
        Assert.Null(computed.Totals.EstimateTotal);
        Assert.All(program.Positions, p => Assert.Equal(TotalSource.Program, p.TotalSource));
        Assert.NotNull(program.Totals.EstimateTotal);
    }

    [Fact]
    public void Смета_РИМ_с_прямыми_ценами_без_индексов_не_досчитывается_как_РМ()
    {
        var file = GrandSmetaSamples.Open(RimDirectWithoutTotals);
        var ex = Assert.Throws<GrandSmetaRefusedException>(() => LocalEstimateReader.Read(file));
        Assert.Equal(GrandSmetaRefusal.NoTotals, ex.Reason);
        Assert.Contains("метод РИМ (нет ресурсных индексов)", ex.Message);
    }

    [Theory]
    [InlineData("Parameters", "PropsConfigName", null, "PropsConfigName")]
    [InlineData("Parameters", "PropsConfigNameModified", "Yes", "PropsConfigNameModified")]
    [InlineData("Parameters", "Mode2020Order", "2025", "Mode2020Order")]
    [InlineData("Indexes", "IndexesMode", "PosOne", "метод не определён")]
    [InlineData(null, "ProgramVersion", "16.2.2.59452", "версия программы 16.2.2.59452")]
    public void Профиль_РМ_проверяется_только_при_досчёте(string? owner, string attribute, string? value, string diagnostic)
    {
        void Change(XDocument x) => (owner is null ? x.Root! : x.Root!.Element(owner)!).SetAttributeValue(attribute, value);

        var absent = GrandSmetaSamples.OpenEditedXml(RmWithoutTotals, Change);
        var ex = Assert.Throws<GrandSmetaRefusedException>(() => LocalEstimateReader.Read(absent));
        Assert.Equal(GrandSmetaRefusal.NoTotals, ex.Reason);
        Assert.Contains(diagnostic, ex.Message);

        var stored = LocalEstimateReader.Read(GrandSmetaSamples.OpenEditedXml(RmRecorded, Change));
        Assert.Empty(stored.Unparsed);
        Assert.All(stored.Positions, p => Assert.Equal(TotalSource.Program, p.TotalSource));
        Assert.Equal(LocalEstimateReader.Read(GrandSmetaSamples.Open(RmRecorded)).Positions.Select(p => p.Total),
            stored.Positions.Select(p => p.Total));
    }

    [Fact]
    public void Неизвестная_версия_РМ_отвергается_на_входе()
    {
        var ex = Assert.Throws<GrandSmetaRefusedException>(() =>
            GrandSmetaSamples.OpenEditedXml(RmWithoutTotals, x => x.Root!.SetAttributeValue("ProgramVersion", "99.1.0")));
        Assert.Equal(GrandSmetaRefusal.UnsupportedVersion, ex.Reason);
    }

    [Fact]
    public void Смешанный_РМ_сохраняет_готовые_итоги_и_называет_позицию_без_итога()
    {
        var file = GrandSmetaSamples.OpenEditedXml(RmRecorded, x => x.Descendants("Position").First().Element("Itog")!.Remove());
        var estimate = LocalEstimateReader.Read(file);
        Assert.Contains("нет итога", Assert.Single(estimate.Unparsed).Reason);
        Assert.NotEmpty(estimate.Positions);
        Assert.All(estimate.Positions, p => Assert.Equal(TotalSource.Program, p.TotalSource));
    }

    [Theory]
    [InlineData("PriceCurr", "Value", null, "Value")]
    [InlineData("Mat", "Quantity", "0,123456789", "округления")]
    public void РМ_без_доказанного_входа_оставляет_позицию_неразобранной(
        string element, string attribute, string? value, string diagnostic)
    {
        var file = GrandSmetaSamples.OpenEditedXml(RmWithoutTotals, x =>
        {
            var material = x.Descendants("Resources").Elements("Mat").First(m => m.Element("PriceCurr") is not null);
            (element == "Mat" ? material : material.Element(element)!).SetAttributeValue(attribute, value);
        });
        var estimate = LocalEstimateReader.Read(file);
        Assert.Contains(diagnostic, Assert.Single(estimate.Unparsed).Reason);
        Assert.Null(estimate.Totals.Total);
        Assert.Contains(estimate.Chapters, c => c.Total is null);
    }

    [Theory]
    [InlineData("PKR", "0,85")]
    [InlineData("NKR", "0,9")]
    public void Индивидуальная_поправка_НР_или_СП_вне_профиля_РМ(string attribute, string value)
    {
        var file = GrandSmetaSamples.OpenEditedXml(RmWithoutTotals, x =>
            x.Descendants("Position").First(p => p.Element("Resources") is not null).SetAttributeValue(attribute, value));
        var estimate = LocalEstimateReader.Read(file);
        Assert.Contains(attribute, Assert.Single(estimate.Unparsed).Reason);
        Assert.Null(estimate.Totals.Total);
    }

    [Fact]
    public void Стоимость_материалов_РМ_совпадает_с_расшифровкой_программы()
    {
        var estimate = LocalEstimateReader.Read(Open(RmWithoutTotals));
        var recorded = XDocument.Parse(DataXmlText(RmRecorded));
        var checkedMaterials = 0;
        var excludedMaterials = 0;
        foreach (var (position, xml) in estimate.Positions.Zip(recorded.Root!.Elements("Chapters").Elements("Chapter").Elements("Position")))
        {
            Assert.Equal(position.Number, (string?)xml.Attribute("Number"));
            var actual = position.Materials.ToList();
            var marker = xml.Element("Itog")!.Descendants("Itog").SingleOrDefault(e => (string?)e.Attribute("DataType") == "MAT");
            var expected = marker?.ElementsAfterSelf("Itog").TakeWhile(e => (string?)e.Attribute("DataType") == "Res").ToList() ?? [];
            var included = actual.Where(m => m.Cost?.UnitPrice is not null).ToList();
            Assert.Equal(expected.Count, included.Count);
            foreach (var (m, line) in included.Zip(expected))
            {
                Assert.Equal((string?)line.Attribute("Caption"), m.Caption);
                Assert.Equal(Number(line, "QuantityTotal"), m.Quantity);
                Assert.Equal(new ResourceCost(Number(line, "ForOneCurr"), Number(line, "TotalCurr"),
                    ResourceTaxBasis.ExcludingVat, ResourceTaxBasis.ExcludingVat), m.Cost);
                checkedMaterials++;
            }
            foreach (var excluded in actual.Except(included))
            {
                Assert.Equal(new ResourceCost(null, 0m, ResourceTaxBasis.Unknown, ResourceTaxBasis.ExcludingVat), excluded.Cost);
                excludedMaterials++;
            }
        }
        Assert.Equal(79, checkedMaterials);
        Assert.Equal(1, excludedMaterials);
    }

    private static decimal Number(XElement line, string attribute) =>
        (string?)line.Attribute(attribute) is { } value
            ? decimal.Parse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture)
            : 0m;

    [Fact]
    public void Цена_по_КА_и_её_досчитанная_сумма_имеют_независимые_основы_НДС()
    {
        var file = GrandSmetaSamples.OpenEditedXml(RmWithoutTotals, x => x.Root!.Elements("AddZatrats")
            .Elements("AddZatrGlava").Elements("AddZatr").Single(a => (string?)a.Attribute("Caption") == "НДС").Remove());
        var position = LocalEstimateReader.Read(file).Positions.First(p => p.MarketAnalysis is not null);
        Assert.NotNull(position.OwnMaterialCost);
        Assert.Equal(position.MarketAnalysis!.Price, position.OwnMaterialCost.UnitPrice);
        Assert.Equal(position.Total, position.OwnMaterialCost.Amount);
        Assert.Equal(ResourceTaxBasis.ExcludingVat, position.OwnMaterialCost.UnitPriceBasis);
        Assert.Equal(ResourceTaxBasis.Unknown, position.OwnMaterialCost.AmountBasis);
    }

    [Theory]
    [InlineData("lsr-16.3.0-vn-no-itog", "Options=\"AddZatr ", "Options=\"AddZatr RoundPos ", "метод БИМ (опция RoundPos)")]
    [InlineData("lsr-16.3.0-rim1-no-itog", "Options=\"AddZatr ZpmByTz ", "Options=\"AddZatr ", "метод РИМ (нет опции ZpmByTz)")]
    [InlineData("lsr-16.3.0-vn-no-itog", "IndexesLinkMode=\"Category\"", "IndexesLinkMode=\"Default\"", "метод БИМ (индексы PosOne, привязка Default)")]
    [InlineData("lsr-16.3.0-vn-no-itog", "MatRoundMode=\"None\"", "MatRoundMode=\"Up\"", "метод БИМ (параметр MatRoundMode=Up)")]
    [InlineData("lsr-16.3.0-rim1-no-itog", " MatDigits=\"4\"", "", "метод РИМ (параметр MatDigits=не указан)")]
    public void Настройка_вне_перечня_отвергнута_с_её_названием(string sample, string from, string to, string named)
    {
        var file = GrandSmetaSamples.OpenEdited(sample, x => x.Replace(from, to));

        var ex = Assert.Throws<GrandSmetaRefusedException>(() => LocalEstimateReader.Read(file));

        Assert.Equal(GrandSmetaRefusal.NoTotals, ex.Reason);
        Assert.Contains($"Смета без итогов, {named}: досчёт не поддерживается", ex.Message);
    }

    /// <summary>Индекс, названный у позиции, но не найденный в документе, — позиция не досчитана и названа, а не
    /// посчитана без индекса; итога её раздела нет — сумма без неё не итог.</summary>
    [Fact]
    public void Позиция_без_своего_индекса_уходит_в_не_разобранные()
    {
        var file = GrandSmetaSamples.OpenEdited("lsr-16.3.0-vn-no-itog",
            x => x.Replace("IndexCode=\"(25), ФЕР, 2 кв 2026 (СМР)\"", "IndexCode=\"нет такого\""));

        var m = LocalEstimateReader.Read(file);

        Assert.NotEmpty(m.Unparsed);
        Assert.All(m.Unparsed, u => Assert.Contains("индекс «нет такого» не найден", u.Reason));
        Assert.Contains(m.Chapters, c => c.Total is null);
        Assert.Null(m.Totals.Total);
    }

    /// <summary>Коэффициент только к базисным ценам (без <c>Curr</c>) — вне перечня: досчёт применил бы его и к
    /// текущим. Позиции, на которые он действует, не досчитаны и названы; остальные досчитаны.</summary>
    [Fact]
    public void Коэффициент_вне_перечня_уводит_свои_позиции_в_не_разобранные()
    {
        var file = GrandSmetaSamples.OpenEditedXml("lsr-16.3.0-vn-no-itog", x =>
        {
            var k = x.Root!.Element("Koefficients")!.Elements("K").First(e => e.Attribute("VrsLinks") is not null);
            k.SetAttributeValue("Options", string.Join(' ', ((string)k.Attribute("Options")!).Split(' ').Where(o => o != "Curr")));
        });

        var m = LocalEstimateReader.Read(file);

        Assert.NotEmpty(m.Unparsed);
        Assert.NotEmpty(m.Positions);
        Assert.All(m.Unparsed, u => Assert.Contains("действует не на базисные и текущие цены вместе", u.Reason));
    }

    /// <summary>Ресурс РИМ без текущей цены, но с базисной, программа оценивает базисной × индекс к ресурсу — такого
    /// в парах нет. Позиция не досчитана и названа, а не посчитана с нулевой ценой.</summary>
    [Fact]
    public void Ресурс_РИМ_без_текущей_цены_уводит_позицию_в_не_разобранные()
    {
        var file = GrandSmetaSamples.OpenEditedXml("lsr-16.3.0-rim1-no-itog", x =>
            x.Descendants("Position").Elements("Resources").Elements("Mat")
                .First(m => m.Element("PriceCurr") is not null && m.Element("PriceBase") is not null)
                .Element("PriceCurr")!.Remove());

        var m = LocalEstimateReader.Read(file);

        var bad = Assert.Single(m.Unparsed);
        Assert.Contains("нет текущей цены: цена по индексу к базисной досчётом не поддерживается", bad.Reason);
    }

    /// <summary>Правила, которые пары проверяют лишь вместе с итогом, должны в них встречаться — иначе сторож
    /// молчит: коэффициент документа с привязкой к разделам (действует не на все позиции своего вида работ) и
    /// неактивная позиция РИМ с ненулевым итогом, не вошедшая в итог раздела.</summary>
    [Theory]
    [InlineData("lsr-16.3.0-rim1-no-itog")]
    [InlineData("lsr-16.3.0-rim2-no-itog")]
    public void Пары_РИМ_проверяют_привязку_к_разделу_и_неактивную_позицию(string sample)
    {
        var bound = XDocument.Parse(GrandSmetaSamples.DataXmlText(sample)).Root!.Element("Koefficients")!.Elements("K")
            .Single(k => (string?)k.Attribute("AllChapters") == "No").Attribute("Code")!.Value;

        var m = LocalEstimateReader.Read(GrandSmetaSamples.Open(sample));

        Assert.Contains(m.Positions, p => p.Coefficients.Any(c => c.Code == bound));
        Assert.Contains(m.Chapters, c => c.Positions.All(p => p.Coefficients.All(k => k.Code != bound)));
        Assert.Contains(m.Positions, p => p.IsInactive && p.Total != 0);
    }

    /// <summary>Номер позиции сквозной по документу («13», подчинённая — «1.1») — ключ пары.</summary>
    private static string Key(LocalEstimatePosition p) => p.Number;
}
