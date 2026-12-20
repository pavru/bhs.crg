using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Tests.QualityDocs;

public class MaterialKeySchemaTests
{
    private const string ArticleId = "078e2c6e-7df6-43d2-8e35-87f5221c7020";

    [Theory]
    [InlineData("{\"$ref\":\"catalog\",\"entryId\":\"" + ArticleId + "\"}")]
    [InlineData("{\"$ref\":\"catalog\",\"entryId\":\"078e2c6e7df643d28e3587f5221c7020\"}")]
    [InlineData("{\"_source\":\"078e2c6e7df643d28e3587f5221c7020\",\"Наименование\":\"Карточка\"}")]
    public void ExactAndPreviousKeysKeepTheSameOrderedSlots(string article)
    {
        var type = Type("ReferenceMaterial", """
            {"fields":[{"key":"Артикул","type":"complex","tags":["identity:2"]},
              {"key":"Наименование","type":"string","tags":["identity:1"]},
              {"key":"Партия","type":"string","tags":["identity:3"]},
              {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
            """);
        var row = Json($$"""{"Партия":"  Партия  1 ","Артикул":{{article}}}""");
        var schema = new MaterialKeySchema([type]);
        var fields = MaterialIdentity.KeysOf([type]);
        var keys = MaterialIdentity.MatchKeysOf(row, fields, schema.ReferenceFields(type.Id), "_source");

        Assert.Equal(["Наименование", "Артикул", "Партия"], fields);
        Assert.Equal(" | " + ArticleId + " | партия 1", keys.Current);
        Assert.Equal(" |  | партия 1", keys.Legacy);
        Assert.Equal(keys.Legacy, MaterialIdentity.KeyOf(row, fields));
        Assert.Equal([keys.Current, keys.Legacy], keys.InPriorityOrder());
    }

    [Fact]
    public void UntaggedReferenceWithSameKeyAsAnotherTypesIdentityKeepsPreviousKey()
    {
        var first = Type("First", """
            {"fields":[{"key":"Артикул","type":"string","tags":["identity:2"]},
              {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
            """);
        var second = Type("Second", """
            {"fields":[{"key":"Наименование","type":"string","tags":["identity:1"]},
              {"key":"Артикул","type":"complex"},
              {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
            """);
        DocumentType[] types = [first, second];
        var row = Json($$"""{"Наименование":"проверка","Артикул":{"$ref":"catalog","entryId":"{{ArticleId}}"} }""");
        var schema = new MaterialKeySchema(types);
        var fields = MaterialIdentity.KeysOf(types);

        foreach (var type in new Guid?[] { first.Id, second.Id, null })
        {
            var keys = MaterialIdentity.MatchKeysOf(row, fields, schema.ReferenceFields(type));
            Assert.Equal("проверка | ", keys.Current);
            Assert.Equal([keys.Current], keys.InPriorityOrder());
        }
    }

    [Fact]
    public void ReferenceIdentityUsesEffectiveFieldsOfBaseTypeAndSubtype()
    {
        var parent = Type("Base", """
            {"fields":[{"key":"Артикул","type":"complex","tags":["identity:2"]}]}
            """);
        var material = Type("Material", """
            {"fields":[{"key":"Наименование","type":"string","tags":["identity:1"]},
              {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
            """, parent.Id);
        var withoutArticle = Type("WithoutArticle", """{"fields":[],"excludedFields":["Артикул"]}""", material.Id);
        DocumentType[] types = [withoutArticle, material, parent];
        var schema = new MaterialKeySchema(types);
        var fields = MaterialIdentity.KeysOf(types);
        var row = Json($$"""{"Наименование":"Материал","Артикул":{"$ref":"catalog","entryId":"{{ArticleId}}"} }""");
        var stampedRow = Json($$"""{"_typeId":"{{material.Id:N}}"}""");

        Assert.False(schema.IsMaterial(parent.Id));
        Assert.True(schema.IsMaterial(material.Id));
        Assert.Equal(material.Id, schema.TypeOf(stampedRow, parent.Id));
        Assert.Equal(parent.Id, schema.TypeOf(row, parent.Id));
        Assert.Equal("материал | " + ArticleId, MaterialIdentity.KeyOf(row, fields, schema.ReferenceFields(parent.Id)));
        Assert.Equal("материал | " + ArticleId, MaterialIdentity.KeyOf(row, fields, schema.ReferenceFields(material.Id)));
        Assert.Equal("материал | ", MaterialIdentity.KeyOf(row, fields, schema.ReferenceFields(withoutArticle.Id)));
        Assert.Equal("материал | " + ArticleId, MaterialIdentity.KeyOf(row, fields, schema.ReferenceFields(null)));
    }

    [Fact]
    public void ContextFieldTypeFollowsGenerationContextKeyRules()
    {
        var first = Type("First", """{"fields":[]}""");
        var second = Type("Second", """{"fields":[]}""");
        var parent = Type("Context", $$"""
            {"fields":[{"key":"Items","type":"array","typeId":"{{first.Id}}"},
              {"key":"items","type":"complex","typeId":"{{second.Id}}"},
              {"key":"Value","type":"complex","typeId":"{{first.Id}}"},{"key":"value","type":"string"},
              {"key":"Records","type":"array","typeId":"{{second.Id}}"}]}
            """);
        var context = new GenerationContext(["Items", "items", "Value", "value", "Records"]);
        foreach (var key in new[] { "Items", "items", "ITEMS", "value", "VALUE", "RECORDS" })
            context.Set(key, Json("{}"));
        var schema = new MaterialKeySchema([parent, first, second]);

        Assert.Equal(new Guid?[] { first.Id, second.Id, null, null, null, second.Id },
            context.Data.Keys.Select(key => schema.ContextFieldType(parent.Id, key)));
        Assert.Null(schema.FieldType(parent.Id, "RECORDS"));

        context.QualityReferenceKey = RefProvenance.NewQualityReferenceKey();
        context.SetTabularBinding("Items", Json("[]"), second.Id);
        context.SetTabularBinding("items", Json("[]"), first.Id);
        context.SetTabularBinding("RECORDS", Json("[]"), first.Id);
        var copy = context.With("Items", Json("{}"));

        Assert.Equal(context.QualityReferenceKey, copy.QualityReferenceKey);
        Assert.Equal(second.Id, schema.ContextFieldType(context, parent.Id, "Items"));
        Assert.Equal(first.Id, schema.ContextFieldType(copy, parent.Id, "Items"));
        Assert.Equal(first.Id, schema.ContextFieldType(copy, parent.Id, "items"));
        Assert.Equal(first.Id, schema.ContextFieldType(copy, parent.Id, "Records"));
        Assert.Null(schema.ContextFieldType(copy, parent.Id, "ITEMS"));
        copy.SetScalarBinding("Records", Json("{}"));
        Assert.Equal(second.Id, schema.ContextFieldType(copy, parent.Id, "RECORDS"));
    }

    private static DocumentType Type(string code, string schema, Guid? parent = null) =>
        DocumentType.Create(code, code, DocumentTypeKind.Composite, parent, JsonDocument.Parse(schema),
            TypeOwner.Core, TypeVisibility.Shared);

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
