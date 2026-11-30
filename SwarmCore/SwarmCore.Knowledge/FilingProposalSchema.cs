using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;

namespace SwarmCore.Knowledge;

/// <summary>The authoring contract includes the vocabulary enforced by the filing checker.</summary>
public static class FilingProposalSchema
{
    public static JsonNode Create() => JsonSerializerOptions.Web.GetJsonSchemaAsNode(typeof(FilingProposal), new()
    {
        TransformSchemaNode = (context, schema) =>
        {
            var owner = context.PropertyInfo?.DeclaringType;
            var name = (context.PropertyInfo?.AttributeProvider as System.Reflection.PropertyInfo)?.Name;
            string[]? values = (owner, name) switch
            {
                var pair when pair == (typeof(FilingCitation), nameof(FilingCitation.Kind)) => ["evidence", "authority"],
                var pair when pair == (typeof(FilingParagraph), nameof(FilingParagraph.Kind)) => ["fact", "argument", "request", "formal"],
                var pair when pair == (typeof(FilingRequirement), nameof(FilingRequirement.Conclusion)) => ["satisfied", "not-applicable", "unresolved"],
                var pair when pair == (typeof(FilingRequirement), nameof(FilingRequirement.Category)) => [.. FilingPreparation.RequiredCategories],
                var pair when pair == (typeof(FilingCollectionDecision), nameof(FilingCollectionDecision.Disposition)) => ["excluded", "duplicate", "unresolved"],
                _ => null,
            };
            if (values is not null) schema["enum"] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            if (owner == typeof(FilingCitation))
            {
                if (name == nameof(FilingCitation.Source))
                    schema["description"] = "Copy the exact original passage SourceId from the completed evidence review, or the fetched legal authority URL. Do not substitute a search alias or display title.";
                if (name == nameof(FilingCitation.Quote))
                    schema["description"] = "Exact original text from Start inclusive through End exclusive; offsets and Version must come from that same original. Do not paraphrase or combine separated passages.";
            }
            if (owner == typeof(FilingCollectionDecision) && name == nameof(FilingCollectionDecision.Source))
                schema["description"] = "Exact attachment source identity from the current collection inventory. Reuse verified collection groups and representative decisions; do not invent identities for missing files.";
            if (owner == typeof(FilingRequirement) && name == nameof(FilingRequirement.Conclusion)
                || owner == typeof(FilingCollectionDecision) && name == nameof(FilingCollectionDecision.Disposition))
                schema["description"] = "Use unresolved when the record cannot establish completion. This preserves a provisional draft and blocks a passing filing check.";
            return schema;
        },
    });
}
