using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BHS.CRG.Modules;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.Data;

/// <summary>По чему запомненное узнаёт ресурс сметы.</summary>
public enum ResourceMatchKind
{
    /// <summary>По коду ресурса из файла. Старше наименования: код называет ресурс, а не описывает его.</summary>
    Code,

    /// <summary>По наименованию ресурса — когда кода в файле нет.</summary>
    Name,

    /// <summary>По паре наименования и единицы ЛСР.</summary>
    NameAndUnit,
}

/// <summary>
/// Запомненное сопоставление «наименование и единица материала ЛСР → позиция номенклатуры» (change
/// <c>plan-08-matching</c>, ТЗ PLAN-9.1, CORE-9, D8 зонтика): выбор сметчика подставляется в материал
/// следующей редакции сам, с пометкой «запомнено». По образцу <c>SupplierMatch</c> модуля <c>costs</c>.
///
/// <para>Прежние правила по коду и имени хранятся для истории.</para>
///
/// <para>Коэффициента нет, как у <c>SupplierMatch</c>: запомненное отвечает на один вопрос — «какая это
/// позиция», а количество материала остаётся в единице файла.</para>
/// </summary>
public sealed class ResourceMatch
{
    /// <summary>Длина отпечатка ключа: SHA-256 шестнадцатеричной строкой.</summary>
    public const int KeyHashLength = 64;

    public const int ByNameLength = 256;

    private ResourceMatch() { }

    public Guid Id { get; private set; }

    public ResourceMatchKind Kind { get; private set; }

    /// <summary>Отпечаток приведённого кода или наименования — по нему запомненное единственно.</summary>
    public string KeyHash { get; private set; } = null!;

    /// <summary>Код или наименование, КАК В ФАЙЛЕ: его видит человек в списке, и по нему ключ пересчитывается,
    /// если правило приведения изменится.</summary>
    public string SourceText { get; private set; } = null!;

    public string? SourceUnit { get; private set; }

    public LegacyResourceMatchStatus? LegacyStatus { get; private set; }

    /// <summary>Позиция номенклатуры ядра — без внешнего ключа (ТЗ CORE-34.1).</summary>
    public Guid NomenclatureId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Кто запомнил или перенацелил последним — справка, а не связь.</summary>
    public Guid? UpdatedBy { get; private set; }

    /// <summary>Имя запомнившего снимком: учётную запись могут удалить, а вопрос «кто это запомнил» останется.</summary>
    public string? UpdatedByName { get; private set; }

    public static ResourceMatch Create(ResourceMatchKey key, Guid nomenclatureId, Guid? by, string? byName)
    {
        var match = new ResourceMatch
        {
            Id = Guid.CreateVersion7(),
            Kind = key.Kind,
            KeyHash = key.Hash,
            SourceUnit = key.Unit,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        match.Point(key.Source, nomenclatureId, by, byName);
        return match;
    }

    /// <summary>Направить запомненное на позицию. Текст ключа кладётся заново: написание в свежем файле могло
    /// отличаться, а список показывает то, что человек видел последним.</summary>
    public void Point(string source, Guid nomenclatureId, Guid? by, string? byName)
    {
        SourceText = source;
        NomenclatureId = nomenclatureId;
        UpdatedBy = by;
        UpdatedByName = PlanText.Clip(byName, ByNameLength);
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    internal void RecordMigration(LegacyResourceMatchStatus status) => LegacyStatus = status;

    internal static void Map(ModelBuilder builder)
    {
        var match = builder.Entity<ResourceMatch>();
        match.ToTable("resource_matches");
        match.HasKey(m => m.Id);
        match.Property(m => m.Id).HasColumnName("id");
        match.Property(m => m.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(16);
        match.Property(m => m.KeyHash).HasColumnName("key_hash").HasMaxLength(KeyHashLength).IsFixedLength();
        match.Property(m => m.SourceText).HasColumnName("source_text");
        match.Property(m => m.SourceUnit).HasColumnName("source_unit").HasMaxLength(EstimateRowMaterial.SourceUnitLength);
        match.Property(m => m.LegacyStatus).HasColumnName("legacy_status").HasConversion<string>().HasMaxLength(16);
        match.Property(m => m.NomenclatureId).HasColumnName("nomenclature_id");
        match.Property(m => m.CreatedAt).HasColumnName("created_at");
        match.Property(m => m.UpdatedAt).HasColumnName("updated_at");
        match.Property(m => m.UpdatedBy).HasColumnName("updated_by");
        match.Property(m => m.UpdatedByName).HasColumnName("updated_by_name").HasMaxLength(ByNameLength);

        // Версия — xmin: её называет правка из списка (If-Match), и она же ловит гонку запоминания.
        match.Property<uint>(PlanDbContext.RowVersion).IsRowVersion();

        // Единственность — правило таблицы: два сопоставления одного ресурса разом иначе дали бы две записи,
        // и подставлялась бы «какая попадётся».
        match.HasIndex(m => new { m.Kind, m.KeyHash }).IsUnique().HasDatabaseName(PlanDbContext.ResourceMatchKey);

        // Удаление позиции номенклатуры спрашивает, кто её держит, — по этой колонке (ТЗ CORE-34.1).
        match.HasIndex(m => m.NomenclatureId).HasDatabaseName("ix_resource_matches_nomenclature_id");
    }
}

public enum LegacyResourceMatchStatus
{
    Migrated,
    Conflict,
    Unresolved,
}

/// <summary>Идентичность материала ЛСР, общая для групп редакции и запомненных сопоставлений.</summary>
public sealed record EstimateMaterialIdentity(string Name, string Unit)
{
    private static readonly HashSet<string> UnitsWithCaseVariants = new(StringComparer.Ordinal)
    {
        "шт", "шт.", "ед", "ед.", "пара", "компл", "компл.", "комплект", "упак", "упак.",
        "мм", "см", "м", "км", "пог. м", "м2", "м²", "м3", "м³", "г", "кг", "т", "л",
    };

    public bool IsComplete => Name.Length > 0 && Unit.Length > 0;

    public static EstimateMaterialIdentity Of(string? name, string? unit) =>
        new(MatchKeyText.Normalize(name ?? ""), NormalizeUnit(StoredUnit(unit)));

    private static string NormalizeUnit(string? unit)
    {
        var text = string.Join(' ', (unit ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var folded = text.ToLowerInvariant();
        if (UnitsWithCaseVariants.Contains(folded)) return folded;

        // «1000 ШТ» и «1000 шт» обозначают одну единицу, а «мВт» и «МВт» — разные масштабы.
        var space = text.IndexOf(' ');
        if (space > 0 && text[..space].All(char.IsAsciiDigit) && UnitsWithCaseVariants.Contains(folded[(space + 1)..]))
            return folded;
        return text;
    }

    public static string? StoredUnit(string? unit) => PlanText.Clip(unit, EstimateRowMaterial.SourceUnitLength);

    public string Hash => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { Name, Unit })));
}

/// <summary>Ключ правила и исходные тексты, которые видит пользователь.</summary>
public sealed record ResourceMatchKey(ResourceMatchKind Kind, string Source, string Hash, string? Unit = null)
{
    public static ResourceMatchKey? Of(string? name, string? unit)
    {
        var identity = EstimateMaterialIdentity.Of(name, unit);
        return identity.IsComplete ? new(ResourceMatchKind.NameAndUnit, name!.Trim(),
            identity.Hash, EstimateMaterialIdentity.StoredUnit(unit)!.Trim()) : null;
    }

    /// <summary>Старый ключ для проверки происхождения сохранённой привязки при переносе.</summary>
    public static ResourceMatchKey? Legacy(ResourceMatchKind kind, string? text)
    {
        if (kind == ResourceMatchKind.Code) text = PlanText.Clip(text, EstimateRowMaterial.SourceCodeLength);
        if (string.IsNullOrWhiteSpace(text)) return null;
        var normalized = MatchKeyText.Normalize(text);
        return normalized.Length == 0
            ? null
            : new(kind, text.Trim(), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))));
    }
}
