using System.Text.Json;
using NJsonSchema;

namespace OBC.Verify.Web.Services.Standard;

/// <summary>
/// Finds the fields that an open schema doesn't list (v3 README section 4.2). They are covered by the hash like any other
/// field, but this verifier can't say what they mean.
/// </summary>
public static class UnknownFields
{
    /// <summary>Distinct paths, such as <c>LineItems[].CostUnit</c>. A closed schema reports its own errors, so it has none.</summary>
    public static IReadOnlyList<string> Find(JsonElement data, JsonSchema schema)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        Walk(data, schema, "", found);
        return [.. found];
    }

    private static void Walk(JsonElement element, JsonSchema schema, string path, SortedSet<string> found)
    {
        schema = schema.ActualSchema;
        if (element.ValueKind == JsonValueKind.Array && schema.Item is { } item)
        {
            foreach (var entry in element.EnumerateArray()) Walk(entry, item, path + "[]", found);
        }
        else if (element.ValueKind == JsonValueKind.Object && schema.ActualProperties.Count > 0)
        {
            foreach (var field in element.EnumerateObject())
            {
                var fieldPath = path.Length == 0 ? field.Name : $"{path}.{field.Name}";
                if (schema.ActualProperties.TryGetValue(field.Name, out var known)) Walk(field.Value, known, fieldPath, found);
                else if (schema.AllowAdditionalProperties) found.Add(fieldPath);
            }
        }
    }
}
