using BHS.CRG.Application.Common;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;

namespace BHS.CRG.Application.Catalog;

public class CatalogHandlers(IRepository<CatalogEntity> repo) :
    IRequestHandler<CreateCatalogEntityCommand, CatalogEntity>,
    IRequestHandler<UpdateCatalogEntityCommand, CatalogEntity>,
    IRequestHandler<DeleteCatalogEntityCommand>,
    IRequestHandler<GetCatalogEntityQuery, CatalogEntity?>,
    IRequestHandler<ListCatalogEntitiesQuery, IReadOnlyList<CatalogEntity>>
{
    public async ValueTask<CatalogEntity> Handle(CreateCatalogEntityCommand cmd, CancellationToken ct)
    {
        var entity = CatalogEntity.Create(cmd.EntityType, cmd.DisplayName, cmd.Data, cmd.OwnerId);
        await repo.AddAsync(entity, ct);
        await repo.SaveChangesAsync(ct);
        return entity;
    }

    public async ValueTask<CatalogEntity> Handle(UpdateCatalogEntityCommand cmd, CancellationToken ct)
    {
        var entity = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"CatalogEntity {cmd.Id} not found");
        entity.Update(cmd.DisplayName, cmd.Data);
        repo.Update(entity);
        await repo.SaveChangesAsync(ct);
        return entity;
    }

    public async ValueTask<Unit> Handle(DeleteCatalogEntityCommand cmd, CancellationToken ct)
    {
        var entity = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"CatalogEntity {cmd.Id} not found");
        repo.Remove(entity);
        await repo.SaveChangesAsync(ct);
        return Unit.Value;
    }

    public ValueTask<CatalogEntity?> Handle(GetCatalogEntityQuery query, CancellationToken ct)
        => new ValueTask<CatalogEntity?>(repo.GetByIdAsync(query.Id, ct));

    public ValueTask<IReadOnlyList<CatalogEntity>> Handle(ListCatalogEntitiesQuery query, CancellationToken ct)
    {
        var type = query.EntityType;
        var owner = query.OwnerId;
        return new ValueTask<IReadOnlyList<CatalogEntity>>(repo.FindAsync(e =>
            (type == null || e.EntityType == type) &&
            (owner == null || e.OwnerId == owner), ct));
    }
}

public class PrimitiveTypeHandlers(IRepository<PrimitiveType> repo, IRepository<DocumentType> docTypeRepo,
    FieldTypeDeclarations? declarations = null) :
    IRequestHandler<ListPrimitiveTypesQuery, IReadOnlyList<PrimitiveType>>,
    IRequestHandler<CreatePrimitiveTypeCommand, PrimitiveType>,
    IRequestHandler<UpdatePrimitiveTypeCommand, PrimitiveType>,
    IRequestHandler<SetPrimitiveTypeGroupCommand, PrimitiveType>,
    IRequestHandler<DeletePrimitiveTypeCommand>
{
    private readonly IReadOnlyList<FieldTypeDeclaration> _declarations =
        (declarations ?? FieldTypeDeclarations.Core).Primitives;

    public ValueTask<IReadOnlyList<PrimitiveType>> Handle(ListPrimitiveTypesQuery _, CancellationToken ct)
        => new ValueTask<IReadOnlyList<PrimitiveType>>(repo.GetAllAsync(ct));

    public async ValueTask<PrimitiveType> Handle(CreatePrimitiveTypeCommand cmd, CancellationToken ct)
    {
        await EnsureCodeUniqueAsync(cmd.Code, excludeId: null, ct);
        FieldTypePolicy.EnsureCodeAvailable(cmd.Code, _declarations);
        var pt = PrimitiveType.Create(cmd.Name, cmd.Code.Trim(), cmd.BaseType, cmd.Description, cmd.Constraints, cmd.AllowedTags);
        await repo.AddAsync(pt, ct);
        await repo.SaveChangesAsync(ct);
        return pt;
    }

    public async ValueTask<PrimitiveType> Handle(UpdatePrimitiveTypeCommand cmd, CancellationToken ct)
    {
        var pt = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"PrimitiveType {cmd.Id} not found");
        await EnsureCodeUniqueAsync(cmd.Code, excludeId: cmd.Id, ct);
        FieldTypePolicy.EnsureDefinitionEditable(pt, _declarations);
        FieldTypePolicy.EnsureCodeAvailable(cmd.Code, _declarations);
        pt.Update(cmd.Name, cmd.Code.Trim(), cmd.Description, cmd.Constraints, cmd.AllowedTags);
        repo.Update(pt);
        await repo.SaveChangesAsync(ct);
        return pt;
    }

    // Код типа поля должен быть уникален (без учёта регистра и краёв).
    private async Task EnsureCodeUniqueAsync(string code, Guid? excludeId, CancellationToken ct)
    {
        var nCode = code.Trim().ToLowerInvariant();
        var all = await repo.GetAllAsync(ct);
        if (all.Any(t => (!excludeId.HasValue || t.Id != excludeId.Value) && t.Code.Trim().ToLowerInvariant() == nCode))
            throw new InvalidRequestException($"Тип поля с кодом «{code.Trim()}» уже существует.");
    }

    public async ValueTask<PrimitiveType> Handle(SetPrimitiveTypeGroupCommand cmd, CancellationToken ct)
    {
        var pt = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"PrimitiveType {cmd.Id} not found");
        FieldTypePolicy.EnsureDefinitionEditable(pt, _declarations);
        pt.SetGroup(cmd.Group);
        repo.Update(pt);
        await repo.SaveChangesAsync(ct);
        return pt;
    }

    // issue #269 (по образцу EnumType #59): удаление типа поля, используемого в схеме какого-либо типа
    // документа, оставило бы поле с висячим typeId. Проверяем перед удалением.
    public async ValueTask<Unit> Handle(DeletePrimitiveTypeCommand cmd, CancellationToken ct)
    {
        var pt = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"PrimitiveType {cmd.Id} not found");
        var allDocTypes = await docTypeRepo.GetAllAsync(ct);
        FieldTypePolicy.EnsureDefinitionEditable(pt, _declarations, deleting: true);
        var usedIn = allDocTypes.Where(t => DocumentTypeSchemaReader.ReferencesPrimitiveType(t.Schema, cmd.Id)).ToList();
        if (usedIn.Count > 0)
            throw new ConflictException(
                $"Нельзя удалить тип поля — используется в схеме: {string.Join(", ", usedIn.Select(t => t.Name))}.");
        repo.Remove(pt);
        await repo.SaveChangesAsync(ct);
        return Unit.Value;
    }
}

public class EnumTypeHandlers(IRepository<EnumType> repo, IRepository<DocumentType> docTypeRepo,
    FieldTypeDeclarations? declarations = null) :
    IRequestHandler<ListEnumTypesQuery, IReadOnlyList<EnumType>>,
    IRequestHandler<CreateEnumTypeCommand, EnumType>,
    IRequestHandler<UpdateEnumTypeCommand, EnumType>,
    IRequestHandler<SetEnumTypeGroupCommand, EnumType>,
    IRequestHandler<DeleteEnumTypeCommand>
{
    private readonly IReadOnlyList<FieldTypeDeclaration> _declarations =
        (declarations ?? FieldTypeDeclarations.Core).Enumerations;

    public ValueTask<IReadOnlyList<EnumType>> Handle(ListEnumTypesQuery _, CancellationToken ct)
        => new ValueTask<IReadOnlyList<EnumType>>(repo.GetAllAsync(ct));

    public async ValueTask<EnumType> Handle(CreateEnumTypeCommand cmd, CancellationToken ct)
    {
        FieldTypePolicy.EnsureCodeAvailable(cmd.Code, _declarations);
        await EnsureCodeUniqueAsync(cmd.Code, excludeId: null, ct);
        var et = EnumType.Create(cmd.Name, cmd.Code.Trim(), cmd.Description, cmd.Values);
        await repo.AddAsync(et, ct);
        await repo.SaveChangesAsync(ct);
        return et;
    }

    public async ValueTask<EnumType> Handle(UpdateEnumTypeCommand cmd, CancellationToken ct)
    {
        var et = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"EnumType {cmd.Id} not found");
        FieldTypePolicy.EnsureDefinitionEditable(et, _declarations);
        FieldTypePolicy.EnsureCodeAvailable(cmd.Code, _declarations);
        await EnsureCodeUniqueAsync(cmd.Code, excludeId: cmd.Id, ct);
        et.Update(cmd.Name, cmd.Code.Trim(), cmd.Description, cmd.Values);
        repo.Update(et);
        await repo.SaveChangesAsync(ct);
        return et;
    }

    // Код типа перечисления должен быть уникален (без учёта регистра и краёв).
    private async Task EnsureCodeUniqueAsync(string code, Guid? excludeId, CancellationToken ct)
    {
        var nCode = code.Trim().ToLowerInvariant();
        var all = await repo.GetAllAsync(ct);
        if (all.Any(t => (!excludeId.HasValue || t.Id != excludeId.Value) && t.Code.Trim().ToLowerInvariant() == nCode))
            throw new InvalidRequestException($"Тип перечисления с кодом «{code.Trim()}» уже существует.");
    }

    public async ValueTask<EnumType> Handle(SetEnumTypeGroupCommand cmd, CancellationToken ct)
    {
        var et = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"EnumType {cmd.Id} not found");
        FieldTypePolicy.EnsureDefinitionEditable(et, _declarations);
        et.SetGroup(cmd.Group);
        repo.Update(et);
        await repo.SaveChangesAsync(ct);
        return et;
    }

    // issue #59 (по прецеденту issue #57 — та же класса бага у DocumentType): удаление типа
    // перечисления, используемого в схеме какого-либо типа документа, оставляло бы enum-поле с
    // висячим typeId — резолв вариантов молча пропадал бы. Проверяем перед удалением.
    public async ValueTask<Unit> Handle(DeleteEnumTypeCommand cmd, CancellationToken ct)
    {
        var et = await repo.GetByIdAsync(cmd.Id, ct)
            ?? throw new NotFoundException($"EnumType {cmd.Id} not found");
        FieldTypePolicy.EnsureDefinitionEditable(et, _declarations, deleting: true);
        var allDocTypes = await docTypeRepo.GetAllAsync(ct);
        var usedIn = allDocTypes.Where(t => DocumentTypeSchemaReader.ReferencesEnumType(t.Schema, cmd.Id)).ToList();
        if (usedIn.Count > 0)
            throw new ConflictException(
                $"Нельзя удалить тип перечисления — используется в схеме: {string.Join(", ", usedIn.Select(t => t.Name))}.");
        repo.Remove(et);
        await repo.SaveChangesAsync(ct);
        return Unit.Value;
    }
}
