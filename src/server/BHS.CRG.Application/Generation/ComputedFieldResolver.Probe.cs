namespace BHS.CRG.Application.Generation;

public static partial class ComputedFieldResolver
{
    private static bool InputReadsChanged(FieldRun run)
    {
        var seen = new HashSet<FieldRun>(ReferenceEqualityComparer.Instance);
        var remaining = new Stack<FieldRun>();
        remaining.Push(run);
        while (remaining.TryPop(out var input))
        {
            if (!seen.Add(input)) continue;
            if (input.Reads.HasChanges) return true;
            foreach (var next in input.Inputs.Values) remaining.Push(next);
        }
        return false;
    }

    // Проверка кандидата выполняется на живых объектах. Ни результат, ни запись
    // не выходят из пробы. Зависимость с собственной записью ждёт своей очереди.
    private static bool? Probe(string root, string blocked, bool isolated,
        Func<PendingField, FieldEvaluation> evaluate, Func<PendingField, FieldRun, bool> inspect)
    {
        var pending = new HashSet<string> { root, blocked };
        var chain = new Stack<PendingField>();
        chain.Push(new PendingField(root, isolated));

        try
        {
            while (true)
            {
                var field = chain.Peek();
                var (run, dependency, replayMismatch) = evaluate(field);
                if (replayMismatch) return null;

                if (dependency is not null)
                {
                    if (!pending.Add(dependency)) return null;
                    var changed = field.Attempt.HasChanges;
                    field.WroteBeforeRead |= changed;
                    chain.Push(new PendingField(dependency, field.Isolated || changed));
                    continue;
                }

                if (field.Key == root) return inspect(field, run);
                if (field.WroteBeforeRead || field.Attempt.HasChanges) return null;

                chain.Pop();
                pending.Remove(field.Key);
                var caller = chain.Peek();
                caller.Inputs.Add(field.Key, run);
                caller.Attempt.Rollback();
                caller.Attempt = new ComputedFieldAttempt();
            }
        }
        finally
        {
            foreach (var field in chain) field.Attempt.Rollback();
        }
    }
}
