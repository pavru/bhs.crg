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
    private static readonly ParserOptions HintParserOptions = Engine.PrepareScript("").ParserOptions! with
    {
        RegExpParseMode = RegExpParseMode.AdaptToInterpreted,
    };

    public IEnumerable<string> GetOrderHints(string expression)
    {
        Script script;
        try { script = new Parser(HintParserOptions).ParseScript(expression); }
        catch (ParseErrorException) { yield break; } // Evaluate сообщит ошибку формулы.

        var pending = new Stack<Node>();
        pending.Push(script);
        while (pending.TryPop(out var node))
        {
            if (node is CallExpression call && call.Arguments.Count == 1 && call.Arguments[0] is StringLiteral key
                && call.Callee is Identifier { Name: "get" }
                    or MemberExpression { Computed: false, Property: Identifier { Name: "get" } }
                    or MemberExpression { Computed: true, Property: StringLiteral { Value: "get" } })
                yield return key.Value;

            Node? skipped = node switch
            {
                ConditionalExpression expr when Truthiness(expr.Test) is { } test => test ? expr.Alternate : expr.Consequent,
                IfStatement branch when Truthiness(branch.Test) is { } test => test ? branch.Alternate : branch.Consequent,
                LogicalExpression logical when SkipsRight(logical) => logical.Right,
                _ => null,
            };
            foreach (var child in node.ChildNodes)
                if (child != skipped) pending.Push(child);
        }
    }

    private static bool SkipsRight(LogicalExpression expression) => expression.Operator switch
    {
        Operator.LogicalAnd => Truthiness(expression.Left) == false,
        Operator.LogicalOr => Truthiness(expression.Left) == true,
        Operator.NullishCoalescing => expression.Left is Literal and not NullLiteral,
        _ => false,
    };

    private static bool? Truthiness(Expression expression) => expression switch
    {
        BooleanLiteral literal => literal.Value,
        NumericLiteral literal => literal.Value != 0,
        StringLiteral literal => literal.Value.Length != 0,
        NullLiteral => false,
        _ => null,
    };

    public object? Evaluate(string expression, Func<string, object?> readField)
    {
        var engine = JintSandbox.Create();
        engine.SetValue("get", readField);

        var result = engine.Evaluate(expression);
        return result.IsNull() || result.IsUndefined() ? null : result.ToObject();
    }
}
