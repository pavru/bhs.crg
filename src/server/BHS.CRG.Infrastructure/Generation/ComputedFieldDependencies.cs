using Acornima;
using Acornima.Ast;
using Jint;

namespace BHS.CRG.Infrastructure.Generation;

internal static class ComputedFieldDependencies
{
    // Используем настройки синтаксиса Jint, включая его режим проверки и разбора регулярных выражений.
    private static readonly ParserOptions ParserOptions = Engine.PrepareScript("").ParserOptions! with
    {
        RegExpParseMode = RegExpParseMode.AdaptToInterpreted,
    };

    [Flags]
    private enum Bindings
    {
        None = 0,
        Get = 1,
        GlobalThis = 2,
        GlobalGetProperty = 4,
    }

    public static IReadOnlyList<string> Read(string expression)
    {
        var scopes = new Dictionary<Node, (Bindings Body, Bindings Parameters)>();
        Script script;
        try
        {
            script = new Parser(ParserOptions with
            {
                OnNode = (node, context) =>
                {
                    if (context.HasScope)
                        scopes[node] = ReadBindings(node, context.Scope);
                },
            }).ParseScript(expression);
        }
        catch (ParseErrorException)
        {
            return []; // Вычисление выдаст предупреждение для этой формулы.
        }

        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(Node Node, Bindings Outer)>();
        pending.Push((script, Bindings.None));
        while (pending.TryPop(out var entry))
        {
            var (node, outer) = entry;
            if (node is CallExpression call && call.Arguments.Count == 1 && call.Arguments[0] is StringLiteral key
                && CallsFieldGetter(call.Callee, outer) && seen.Add(key.Value))
                keys.Add(key.Value);

            if (node.ChildNodes.IsEmpty()) continue;

            var (body, parameters) = scopes.GetValueOrDefault(node);
            foreach (var child in node.ChildNodes.Reverse())
            {
                // Значения параметров функции не видят объявлений её тела. Выражение switch
                // вычисляется во внешней области, до объявления переменных в ветках.
                var local = node switch
                {
                    IFunction function when child != function.Body => parameters,
                    SwitchStatement statement when child == statement.Discriminant => Bindings.None,
                    _ => body,
                };
                pending.Push((child, outer | local));
            }
        }
        return keys;
    }

    private static (Bindings Body, Bindings Parameters) ReadBindings(Node node, in Scope scope)
    {
        var parameters = Names(scope.VarVariables[..scope.VarParamCount]);
        var self = node switch
        {
            FunctionExpression function => Name(function.Id?.Name),
            IClass @class => Name(@class.Id?.Name),
            _ => Bindings.None,
        };
        var functions = Names(scope.Functions);
        var body = self | parameters | Names(scope.LexicalVariables) | functions;
        // var в самом скрипте объявляет свойство глобального объекта. Функция с тем же именем
        // заменяет значение этого свойства, в том числе для вызовов globalThis.get.
        if (scope.CurrentVarScopeIndex != 0) body |= Names(scope.VarVariables[scope.VarParamCount..]);
        if (node is Script && (functions & Bindings.Get) != 0) body |= Bindings.GlobalGetProperty;
        return (body, self | parameters);
    }

    private static Bindings Names(ReadOnlySpan<Identifier> names)
    {
        var bindings = Bindings.None;
        foreach (var name in names)
            bindings |= Name(name.Name);
        return bindings;
    }

    private static Bindings Name(string? name) => name switch
    {
        "get" => Bindings.Get,
        "globalThis" => Bindings.GlobalThis,
        _ => Bindings.None,
    };

    private static bool CallsFieldGetter(Expression callee, Bindings bindings)
    {
        return callee switch
        {
            Identifier { Name: "get" } => (bindings & Bindings.Get) == 0,
            MemberExpression { Object: Identifier { Name: "globalThis" } } member
                when (bindings & (Bindings.GlobalThis | Bindings.GlobalGetProperty)) == 0 => member switch
                {
                    { Computed: false, Property: Identifier { Name: "get" } } => true,
                    { Computed: true, Property: StringLiteral { Value: "get" } } => true,
                    _ => false,
                },
            _ => false,
        };
    }
}
