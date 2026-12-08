using System.Text.Json;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

public static class FieldTypeProjector
{
    public static async Task ProjectAsync(AppDbContext db, IEnumerable<FieldTypeDeclaration> declarations, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var definitions = declarations.ToArray();
        if (definitions.OfType<EnumTypeDeclaration>().Any(spec => spec.Id != ClassificationTrees.EnumId))
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.ManagedEnumValues})", ct);
        if (definitions.Any(spec => spec is PrimitiveTypeDeclaration || spec.Id == ClassificationTrees.EnumId))
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CustomClassificationTrees})", ct);
        foreach (var declaration in definitions)
        {
            switch (declaration)
            {
                case PrimitiveTypeDeclaration primitive:
                    await ProjectAsync(db, primitive, ct);
                    break;
                case EnumTypeDeclaration enumeration:
                    await ProjectAsync(db, enumeration, ct);
                    break;
            }
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private static async Task ProjectAsync(AppDbContext db, PrimitiveTypeDeclaration spec, CancellationToken ct)
    {
        var normalized = spec.Code.ToLowerInvariant();
        var rows = await db.PrimitiveTypes.Where(type => type.Id == spec.Id
            || type.Code.Trim().ToLower() == normalized).ToListAsync(ct);
        if (rows.Count == 1)
        {
            var existing = rows[0];
            EnsureManaged(existing, spec);
            FieldTypePolicy.Validate(existing, spec);
            return;
        }
        if (rows.Count != 0) throw FieldTypePolicy.Collision(spec);
        db.PrimitiveTypes.Add(Create(spec, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }

    private static async Task ProjectAsync(AppDbContext db, EnumTypeDeclaration spec, CancellationToken ct)
    {
        var normalized = spec.Code.ToLowerInvariant();
        var rows = await db.EnumTypes.Where(type => type.Id == spec.Id
            || type.Code.Trim().ToLower() == normalized).ToListAsync(ct);
        if (rows.Count == 1)
        {
            var existing = rows[0];
            EnsureManaged(existing, spec);
            FieldTypePolicy.Validate(existing, spec);
            if (!existing.ProtectedValueCodes.SequenceEqual(spec.Values.Select(value => value.Code)))
                throw FieldTypePolicy.Collision(spec);
            return;
        }
        if (rows.Count != 0) throw FieldTypePolicy.Collision(spec);
        db.EnumTypes.Add(Create(spec, spec.Values, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }

    public static void EnsureManaged(IFieldType existing, FieldTypeDeclaration spec)
    {
        if (!existing.IsSystemManaged || existing.Id != spec.Id || existing.Code != spec.Code
            || existing.Module != spec.Module || existing.EditLevel != spec.EditLevel)
            throw FieldTypePolicy.Collision(spec);
    }

    private static PrimitiveType Create(PrimitiveTypeDeclaration spec, DateTimeOffset created, DateTimeOffset updated)
    {
        var type = PrimitiveType.Restore(spec.Id, spec.Name, spec.Code, spec.BaseType, spec.Description,
            JsonDocument.Parse(spec.Constraints.GetRawText()), created, updated, spec.AllowedTags, spec.Group);
        type.ConfirmDeclaration(spec.Module, spec.EditLevel);
        return type;
    }

    private static EnumType Create(EnumTypeDeclaration spec, IEnumerable<EnumValue> values,
        DateTimeOffset created, DateTimeOffset updated)
    {
        var type = EnumType.Restore(spec.Id, spec.Name, spec.Code, spec.Description,
            FieldTypePolicy.ValuesJson(values), created, updated, spec.Group);
        type.ConfirmDeclaration(spec.Module, spec.EditLevel, spec.Values.Select(value => value.Code).ToArray());
        return type;
    }
}
