using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Catalog;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private bool ImportsManagedEnums(BackupManifest manifest) =>
        manifest.EnumTypes?.Any(item => _fieldTypes.Enumerations.Any(spec =>
            spec.Id != ClassificationTrees.EnumId && spec.MatchesIdentity(item.Id, item.Code))) == true;

    private async Task ValidateManifestFieldTypesAsync(BackupManifest manifest, CancellationToken ct)
    {
        if (manifest.PrimitiveTypes is { Length: > 0 } primitives)
        {
            var local = await db.PrimitiveTypes.AsNoTracking().ToListAsync(ct);
            var declared = new HashSet<Guid>();
            foreach (var item in primitives)
            {
                var spec = FindDeclaration(_fieldTypes.Primitives, item.Id, item.Code);
                if (spec is null)
                {
                    FieldTypePolicy.ValidateUserMetadata(item.Module, item.EditLevel, item.IsSystemManaged);
                    EnsureNoManagedCollision(local, item.Id, item.Code);
                    continue;
                }

                ValidateImportedDeclaration(spec, declared, local, item.Id, item.Code,
                    item.Module, item.EditLevel, item.IsSystemManaged);
                if (item.Constraints.ValueKind != JsonValueKind.Object) throw FieldTypePolicy.Collision(spec);
                using var constraints = JsonDocument.Parse(item.Constraints.GetRawText());
                FieldTypePolicy.Validate(PrimitiveType.Restore(item.Id, item.Name, item.Code, item.BaseType,
                    item.Description, constraints, item.CreatedAt, item.UpdatedAt,
                    (IEnumerable<string>?)item.AllowedTags ?? spec.AllowedTags, item.Group), spec);
            }
        }

        if (manifest.EnumTypes is { Length: > 0 } enumerations)
        {
            var local = await db.EnumTypes.AsNoTracking().ToListAsync(ct);
            var declared = new HashSet<Guid>();
            foreach (var item in enumerations)
            {
                var spec = FindDeclaration(_fieldTypes.Enumerations, item.Id, item.Code);
                if (spec is null)
                {
                    FieldTypePolicy.ValidateUserMetadata(item.Module, item.EditLevel, item.IsSystemManaged);
                    EnsureNoManagedCollision(local, item.Id, item.Code);
                    continue;
                }

                ValidateImportedDeclaration(spec, declared, local, item.Id, item.Code,
                    item.Module, item.EditLevel, item.IsSystemManaged);
                if (item.Values.ValueKind != JsonValueKind.Array) throw FieldTypePolicy.Collision(spec);
                using var values = JsonDocument.Parse(item.Values.GetRawText());
                var incoming = FieldTypePolicy.Validate(EnumType.Restore(item.Id, item.Name, item.Code, item.Description,
                    values, item.CreatedAt, item.UpdatedAt, item.Group), spec);
                if (spec.Id != ClassificationTrees.EnumId && local.SingleOrDefault(type => type.Id == item.Id) is { } existing)
                    CompatibleEnumAdditions(existing, incoming, spec);
            }
        }
    }

    private static (EnumValue[] Saved, EnumValue[] Added) CompatibleEnumAdditions(
        EnumType existing, EnumValue[] incoming, EnumTypeDeclaration spec)
    {
        FieldTypeProjector.EnsureManaged(existing, spec);
        var saved = FieldTypePolicy.Validate(existing, spec);
        var known = saved.ToDictionary(value => value.Code, StringComparer.OrdinalIgnoreCase);
        if (incoming.Any(value => known.TryGetValue(value.Code, out var savedValue) && value.Code != savedValue.Code))
            throw FieldTypePolicy.Collision(spec);
        return (saved, incoming.Where(value => !known.ContainsKey(value.Code)).ToArray());
    }

    private static void ValidateImportedDeclaration(FieldTypeDeclaration spec, HashSet<Guid> declared,
        IEnumerable<IFieldType> local, Guid id, string code, string? module, string? editLevel, bool? isSystemManaged)
    {
        FieldTypePolicy.ValidateMetadata(spec, module, editLevel, isSystemManaged);
        EnsureNoOtherOwnerOfCode(local, id, code);
        if (!declared.Add(spec.Id)) throw FieldTypePolicy.Collision(spec);
        if (local.SingleOrDefault(type => type.Id == id) is { } existing)
            FieldTypeProjector.EnsureManaged(existing, spec);
    }

    private async Task RestorePrimitiveTypesAsync(
        BackupPrimitiveType[] items, RestoreStats stats, CancellationToken ct)
    {
        var local = await db.PrimitiveTypes.AsNoTracking().ToListAsync(ct);
        foreach (var item in items)
        {
            var existing = local.SingleOrDefault(type => type.Id == item.Id);
            var spec = FindDeclaration(_fieldTypes.Primitives, item.Id, item.Code);
            var entity = PrimitiveType.Restore(
                item.Id, item.Name, item.Code, item.BaseType, item.Description,
                JsonDocument.Parse(item.Constraints.GetRawText()), item.CreatedAt, item.UpdatedAt,
                allowedTags: (IEnumerable<string>?)item.AllowedTags ?? spec?.AllowedTags ?? existing?.AllowedTags,
                group: item.Group);
            if (spec is not null)
            {
                EnsureNoOtherOwnerOfCode(local, item.Id, item.Code);
                FieldTypePolicy.ValidateMetadata(spec, item.Module, item.EditLevel, item.IsSystemManaged);
                FieldTypePolicy.Validate(entity, spec);
                if (existing is not null)
                {
                    FieldTypeProjector.EnsureManaged(existing, spec);
                    FieldTypePolicy.Validate(existing, spec);
                    continue;
                }
                entity.ConfirmDeclaration(spec.Module, spec.EditLevel);
            }
            else
            {
                FieldTypePolicy.ValidateUserMetadata(item.Module, item.EditLevel, item.IsSystemManaged);
                EnsureNoManagedCollision(local, item.Id, item.Code);
            }

            db.Entry(entity).State = existing is not null ? EntityState.Modified : EntityState.Added;
            if (existing is not null) stats.PrimitiveTypesUpdated++; else stats.PrimitiveTypesCreated++;
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static T? FindDeclaration<T>(IEnumerable<T> declarations, Guid id, string code)
        where T : FieldTypeDeclaration
    {
        var matches = declarations.Where(spec => spec.MatchesIdentity(id, code)).ToArray();
        if (matches.Length > 1)
            throw new ConflictException($"Код «{code}» и идентификатор относятся к разным системным объявлениям.");
        return matches.SingleOrDefault();
    }

    private static void EnsureNoManagedCollision(IEnumerable<IFieldType> local, Guid id, string code)
    {
        if (local.Any(type => type.IsSystemManaged && (type.Id == id
            || string.Equals(type.Code, code.Trim(), StringComparison.OrdinalIgnoreCase))))
            throw new ConflictException($"Копия пытается заменить управляемый тип поля «{code}».");
    }

    private static void EnsureNoOtherOwnerOfCode(IEnumerable<IFieldType> local, Guid id, string code)
    {
        if (local.Any(type => type.Id != id && string.Equals(type.Code.Trim(), code.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new ConflictException($"Код управляемого типа поля «{code}» занят другим определением.");
    }
}
