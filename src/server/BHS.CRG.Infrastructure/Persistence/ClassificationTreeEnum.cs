using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Проекция защищённого расширяемого перечисления. Использует тот же замок, что и узлы.</summary>
public static class ClassificationTreeEnum
{
    public static async Task ProjectAsync(AppDbContext db, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CustomClassificationTrees})", ct);
        var candidates = await db.EnumTypes
            .Where(item => item.Id == ClassificationTrees.EnumId || item.Code.Trim().ToLower() == ClassificationTrees.EnumCode)
            .ToListAsync(ct);
        var existing = candidates.SingleOrDefault(item =>
            item.Id == ClassificationTrees.EnumId && item.Code == ClassificationTrees.EnumCode);
        if (candidates.Any(item => item != existing))
            throw new ConflictException("Код «classification-tree» или идентификатор перечисления занят чужим определением.");

        if (existing is null)
        {
            db.EnumTypes.Add(EnumType.Restore(ClassificationTrees.EnumId, ClassificationTrees.EnumName,
                ClassificationTrees.EnumCode, null, ClassificationTrees.OptionsJson(ClassificationTrees.SystemOptions),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(ct);
        }
        else
        {
            ReadValidatedOptions(existing);
        }

        if (tx is not null) await tx.CommitAsync(ct);
    }

    public static ClassificationTrees.Option[] ReadValidatedOptions(EnumType definition)
    {
        if (definition.Id != ClassificationTrees.EnumId || definition.Code != ClassificationTrees.EnumCode
            || definition.Name != ClassificationTrees.EnumName || definition.Description is not null || definition.Group is not null)
            throw new ConflictException("Определение перечисления «Дерево групп» должно совпадать с объявлением ядра.");

        ClassificationTrees.Option[] values;
        try { values = ClassificationTrees.ReadOptions(definition.Values); }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            throw new ConflictException("Варианты перечисления «Дерево групп» должны содержать код и название.");
        }

        if (values.Any(value => value.Code.Length == 0 || value.Code != value.Code.Trim()
                || string.IsNullOrWhiteSpace(value.Label))
            || values.Select(value => value.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length
            || !ClassificationTrees.SystemOptions.All(values.Contains))
            throw new ConflictException("Значения «Дерева групп» должны иметь уникальные коды и сохранять системные варианты.");
        return values;
    }
}
