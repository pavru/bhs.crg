using Acornima;
using Acornima.Ast;
using BHS.CRG.Application.Generation;
using BHS.CRG.Infrastructure.Scripting;
using Jint;   // расширения JsValue: IsNull/IsUndefined

namespace BHS.CRG.Infrastructure.Generation;

/// <summary>
/// Jint-реализация <see cref="IExpressionEvaluator"/> (issue #368). Ограничения песочницы — общие с
/// вычисляемыми колонками наборов данных, см. <see cref="JintSandbox"/>. Значения полей доступны
/// через <c>get("ключ")</c> — функция, а не переменные, потому что ключи полей бывают
/// кириллическими/невалидными JS-идентификаторами.
/// </summary>
public class JintExpressionEvaluator : IExpressionEvaluator
{
    public IReadOnlyList<string> ReferencedKeys(string expression)
    {
        Script script;
        try
        {
            script = new Parser(new ParserOptions { RegExpParseMode = RegExpParseMode.Skip }).ParseScript(expression);
        }
        catch (ParseErrorException)
        {
            return []; // Вычисление выдаст диагностику для этой формулы.
        }

        var keys = new List<string>();
        foreach (var call in script.DescendantNodes().OfType<CallExpression>())
            if (call.Callee is Identifier { Name: "get" } && call.Arguments.Count == 1
                && call.Arguments[0] is StringLiteral key)
                keys.Add(key.Value);
        return keys.Distinct(StringComparer.Ordinal).ToList();
    }

    public object? Evaluate(string expression, IReadOnlyDictionary<string, object?> variables)
    {
        var engine = JintSandbox.Create();

        engine.SetValue("get", new Func<string, object?>(key =>
        {
            if (variables.TryGetValue(key, out var value)) return value;
            var matches = variables.Where(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            return matches is [var match] ? match.Value : null;
        }));

        var result = engine.Evaluate(expression);
        return result.IsNull() || result.IsUndefined() ? null : result.ToObject();
    }
}
