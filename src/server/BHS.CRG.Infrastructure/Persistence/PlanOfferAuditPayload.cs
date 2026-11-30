using System.Globalization;
using System.Text.RegularExpressions;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Закрытый список форм прежних и новых записей КП. Используется при старте и восстановлении.</summary>
internal static class PlanOfferAuditPayload
{
    private const string Money = @"-?(?:[0-9]{1,3}(?:[ \u00A0\u202F][0-9]{3})+|[0-9]+),[0-9]{2}";
    private const string Percent = @"-?[0-9]+(?:\.[0-9]+)?";
    private const string Date = @"(?<date>[0-9]{2}\.[0-9]{2}\.[0-9]{4})";
    private const string Count = "[0-9]+";
    private const string Removed = "денежная деталь удалена";
    private const string Prefix = "КП v1; версия " + Count + "; ";
    private const string HeaderFields = "(?:дата|заказчик|режим НДС|ставка НДС|реквизиты)";
    private const string MarkupLevels = "(?:КП|разделы|строки)";

    private static readonly Side BeforeEdit = new(Prefix + "до правки");

    private static readonly Dictionary<string, (Side? Before, Side? After)> Forms = new(StringComparer.Ordinal)
    {
        ["plan.offer.created"] = (null, new(Prefix + $"смета, редакция {Count}; строк {Count}",
            $@"смета «[\s\S]*», редакция {Count}; строк {Count}; итого {{money}}")),
        ["plan.offer.created-from-pricelist"] = (null, new(Prefix + $"прайс-лист, цены на {Date}; строк {Count}",
            $"цены на {Date}; строк {Count}; итого {{money}}")),
        ["plan.offer.repriced-from-pricelist"] = (null, new(Prefix + $"цены на {Date}; изменено строк: {Count}",
            $"цены на {Date}; изменено строк: {Count}; итого {{money}}")),
        ["plan.offer.deleted"] = (new(Prefix + $"черновик; основание: (?:смета|прайс-лист); строк {Count}",
            "итого {money}"), null),
        ["plan.offer.changed"] = Pair(
            Prefix + $"изменены поля: (?:нет|{HeaderFields}(?:, {HeaderFields}){{0,4}})",
            $"дата {Date}; НДС (?:none|included|on-top)(?: {Percent} %)?; итого {{money}}"),
        ["plan.offer.markups"] = Pair(
            Prefix + $"уровни наценки: (?:нет|{MarkupLevels}(?:, {MarkupLevels}){{0,2}}); изменено строк: {Count}",
            $"наценка {{markup}} %; разделов со своей: {Count}; строк со своей: {Count}; итого {{money}}"),
    };

    internal static readonly string[] Actions = [.. Forms.Keys];

    internal static Result Read(string action, string? before, string? after)
    {
        if (!Forms.TryGetValue(action, out var sides)) return new(before, after, false, null);

        var old = Classify(sides.Before, before);
        var next = Classify(sides.After, after);
        if (old.Kind == Kind.Unknown) return new(before, after, false, "Before: неизвестный формат");
        if (next.Kind == Kind.Unknown) return new(before, after, false, "After: неизвестный формат");
        if (old.Kind != Kind.Absent && next.Kind != Kind.Absent && old.Kind != next.Kind)
            return new(before, after, false, "Before/After: смешанные форматы");

        return new(old.Value, next.Value, old.Kind == Kind.Legacy || next.Kind == Kind.Legacy, null);
    }

    private static (Side Before, Side After) Pair(string current, string legacy) =>
        (new(BeforeEdit.Current, legacy), new(current, legacy));

    private static (Kind Kind, string? Value) Classify(Side? side, string? text)
    {
        if (side is null) return (text is null ? Kind.Absent : Kind.Unknown, text);
        if (text is null) return (Kind.Unknown, null);
        if (Matches(side.Current, text).Success) return (Kind.Current, text);
        if (side.Clean is not null && Matches(side.Clean, text).Success) return (Kind.Clean, text);
        if (side.Legacy is null) return (Kind.Unknown, text);

        var match = Matches(side.Legacy, text);
        if (!match.Success) return (Kind.Unknown, text);
        var money = match.Groups["money"];
        var markup = match.Groups["markup"];
        var clean = text[..money.Index] + Removed;
        if (markup.Success) clean = clean[..markup.Index] + Removed + clean[(markup.Index + markup.Length)..];
        return (Kind.Legacy, clean);
    }

    private static Match Matches(Regex regex, string text)
    {
        var match = regex.Match(text);
        var date = match.Groups["date"];
        return !date.Success || DateOnly.TryParseExact(date.Value, "dd.MM.yyyy",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? match : Match.Empty;
    }

    private static Regex Pattern(string text) =>
        new(@"\A" + text + @"\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private sealed class Side(Regex current, string? legacy)
    {
        internal Side(string current, string? legacy = null) : this(Pattern(current), legacy) { }

        internal Regex Current { get; } = current;
        internal Regex? Legacy { get; } = legacy is null ? null : Pattern(legacy
            .Replace("{money}", $"(?<money>{Money})").Replace("{markup}", $"(?<markup>{Percent})"));
        internal Regex? Clean { get; } = legacy is null ? null : Pattern(legacy
            .Replace("{money}", Removed).Replace("{markup}", Removed));
    }

    private enum Kind { Unknown, Absent, Legacy, Clean, Current }

    internal readonly record struct Result(string? Before, string? After, bool Changed, string? Error);
}
