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
        GlobalThisProperty = 8,
        LocalThis = 16,
    }

    private readonly record struct GlobalWrites(Bindings Assigned, Bindings Replaced)
    {
        public Bindings Apply(Bindings before) => (before & ~Assigned) | Replaced;

        public GlobalWrites Then(GlobalWrites next) => new(Assigned | next.Assigned, next.Apply(Replaced));

        public GlobalWrites Either(GlobalWrites other)
        {
            var cleared = (Assigned & ~Replaced) | (other.Assigned & ~other.Replaced);
            var replaced = Replaced & other.Replaced;
            return new(cleared | replaced, replaced);
        }

        public GlobalWrites WithoutLocals(Bindings scope)
        {
            var locals = Bindings.None;
            if ((scope & Bindings.Get) != 0) locals |= Bindings.GlobalGetProperty;
            if ((scope & Bindings.GlobalThis) != 0) locals |= Bindings.GlobalThisProperty;
            return new(Assigned & ~locals, Replaced & ~locals);
        }
    }

    public static IReadOnlyList<string> Read(string expression)
    {
        var scopes = new Dictionary<Node, (Bindings Body, Bindings Parameters)>();
        var writes = new Dictionary<Node, GlobalWrites>();
        Script script;
        try
        {
            script = new Parser(ParserOptions with
            {
                OnNode = (node, context) =>
                {
                    if (context.HasScope)
                        scopes[node] = ReadBindings(node, context.Scope);

                    if (node is VariableDeclaration { Kind: VariableDeclarationKind.Var } declaration
                        && context.ScopeStack[^1].CurrentVarScopeIndex == 0)
                    {
                        foreach (var declarator in declaration.Declarations)
                            writes[declarator] = ReadGlobalWrite(declarator.Id, declarator.Init);
                    }

                    var effect = node is AssignmentExpression { Operator: Operator.Assignment } assignment
                        && context.ScopeStack[^1].CurrentVarScopeIndex == 0
                        ? ReadGlobalWrite(assignment.Left, assignment.Right)
                        : SummarizeWrites(node, writes);
                    if (effect.Assigned != Bindings.None)
                        writes[node] = effect.WithoutLocals(scopes.GetValueOrDefault(node).Body);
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
        var children = new List<(Node Node, Bindings Outer)>();
        pending.Push((script, Bindings.None));
        while (pending.TryPop(out var entry))
        {
            var (node, outer) = entry;
            if (node is CallExpression call && call.Arguments.Count == 1 && call.Arguments[0] is StringLiteral key
                && CallsFieldGetter(call.Callee, outer) && seen.Add(key.Value))
                keys.Add(key.Value);

            if (node.ChildNodes.IsEmpty()) continue;

            var (body, parameters) = scopes.GetValueOrDefault(node);
            foreach (var child in node.ChildNodes)
            {
                // Значения параметров функции не видят объявлений её тела. Выражение switch
                // вычисляется во внешней области, до объявления переменных в ветках.
                var local = node switch
                {
                    IFunction function when child != function.Body => parameters,
                    SwitchStatement statement when child == statement.Discriminant => Bindings.None,
                    PropertyDefinition property when child == property.Value => body | Bindings.LocalThis,
                    _ => body,
                };
                var inside = outer | local;
                children.Add((child, inside));
                // Запись var видна после инициализатора. Ветви и функции могут исполняться
                // отдельно, поэтому переносим известные присваивания только по прямому порядку.
                if (node is Script or BlockStatement or VariableDeclaration)
                    outer = writes.GetValueOrDefault(child).WithoutLocals(inside).Apply(outer);
            }
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push(children[i]);
            children.Clear();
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
        var ownThis = node is (IFunction and not ArrowFunctionExpression) or StaticBlock
            ? Bindings.LocalThis : Bindings.None;
        var body = self | ownThis | parameters | Names(scope.LexicalVariables) | functions;
        // var в самом скрипте объявляет свойство глобального объекта. Функция с тем же именем
        // заменяет значение этого свойства, в том числе для вызовов globalThis.get.
        if (scope.CurrentVarScopeIndex != 0) body |= Names(scope.VarVariables[scope.VarParamCount..]);
        if (node is Script && (functions & Bindings.Get) != 0) body |= Bindings.GlobalGetProperty;
        return (body, self | ownThis | parameters);
    }

    private static GlobalWrites SummarizeWrites(Node node, Dictionary<Node, GlobalWrites> writes)
    {
        if (node is IfStatement branch)
        {
            var consequent = writes.GetValueOrDefault(branch.Consequent);
            var alternate = branch.Alternate is { } otherwise ? writes.GetValueOrDefault(otherwise) : default;
            return branch.Test is BooleanLiteral condition
                ? (condition.Value ? consequent : alternate)
                : consequent.Either(alternate);
        }

        var straightLine = node is BlockStatement or VariableDeclaration or ExpressionStatement or LabeledStatement;
        var conditional = node is ForStatement or ForInStatement or ForOfStatement or WhileStatement or DoWhileStatement
            or SwitchStatement or SwitchCase or TryStatement or CatchClause or WithStatement;
        if (!straightLine && !conditional) return default;

        var result = default(GlobalWrites);
        foreach (var child in node.ChildNodes)
        {
            var effect = writes.GetValueOrDefault(child);
            // Если выполнение участка неизвестно, переносим только утрату уверенности
            // в прежней подмене. Новая подмена может не состояться.
            result = result.Then(conditional ? effect.Either(default) : effect);
        }
        return result;
    }

    private static GlobalWrites ReadGlobalWrite(Node target, Expression? initializer)
    {
        // Без инициализатора var сохраняет текущее свойство. Значение из неизвестного
        // выражения может снова указывать на функцию движка, поэтому снимаем прежний вывод.
        if (initializer is null) return default;

        return target switch
        {
            Identifier { Name: "get" } => new(Bindings.GlobalGetProperty,
                IsReplacementValue(initializer) ? Bindings.GlobalGetProperty : Bindings.None),
            Identifier { Name: "globalThis" } => new(Bindings.GlobalThisProperty,
                initializer is ObjectExpression obj && HasOwnReplacementGet(obj)
                    ? Bindings.GlobalThisProperty : Bindings.None),
            MemberExpression member when IsGetterMember(member) => member.Object switch
            {
                Identifier { Name: "globalThis" } => new(Bindings.GlobalThisProperty | Bindings.GlobalGetProperty, Bindings.None),
                ThisExpression => new(Bindings.GlobalGetProperty, Bindings.None),
                _ => default,
            },
            _ => default,
        };
    }

    private static bool IsReplacementValue(Node value) => value is IFunction or Literal or ObjectExpression or ArrayExpression;

    private static bool HasOwnReplacementGet(ObjectExpression obj)
    {
        var replaced = false;
        foreach (var node in obj.Properties)
        {
            if (node is not Property { Computed: false } property)
                replaced = false;
            else if (property.Key is Identifier { Name: "get" } or StringLiteral { Value: "get" })
                replaced = property.Kind == PropertyKind.Init && IsReplacementValue(property.Value);
        }
        return replaced;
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

    private static bool IsGetterMember(MemberExpression member) => member is
        { Computed: false, Property: Identifier { Name: "get" } }
        or { Computed: true, Property: StringLiteral { Value: "get" } };

    private static bool CallsFieldGetter(Expression callee, Bindings bindings)
    {
        return callee switch
        {
            Identifier { Name: "get" } => (bindings & (Bindings.Get | Bindings.GlobalGetProperty)) == 0,
            MemberExpression member when IsGetterMember(member) => member.Object switch
                    {
                        Identifier { Name: "globalThis" } =>
                            (bindings & (Bindings.GlobalThis | Bindings.GlobalThisProperty | Bindings.GlobalGetProperty)) == 0,
                        ThisExpression => (bindings & (Bindings.LocalThis | Bindings.GlobalGetProperty)) == 0,
                        _ => false,
                    },
            _ => false,
        };
    }
}
