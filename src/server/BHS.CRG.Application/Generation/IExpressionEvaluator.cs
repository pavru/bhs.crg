namespace BHS.CRG.Application.Generation;

/// <summary>
/// Вычислитель выражений расчётных полей (issue #368). Абстрагирует движок (Jint) от Application:
/// обход схемы и диагностика (<see cref="ComputedFieldResolver"/>) тестируются без движка.
/// Выражение читает значения полей через функцию <c>get("ключ")</c>. Реализация обязана быть
/// песочницей (таймаут, лимит рекурсии) — недоверенный ввод админа.
/// </summary>
public interface IExpressionEvaluator
{
    /// <summary>Вычисляет выражение. Штатный <c>get(key)</c> вызывает <paramref name="readField"/>.
    /// Исключения движка и ошибки выражения обрабатывает вызывающий.</summary>
    object? Evaluate(string expression, Func<string, object?> readField);
}
