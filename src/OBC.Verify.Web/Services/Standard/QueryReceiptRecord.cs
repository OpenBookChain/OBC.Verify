using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OBC.Verify.Web.Services.Standard;

/// <summary>An <c>obc.query-receipt/1</c> record (standards/v3/types/query-receipt/1/README.md).</summary>
public static class QueryReceiptRecord
{
    public const string Type = "query-receipt";

    /// <summary>Section 2: the document id, which anyone holding the queryId can compute.</summary>
    public static string DocumentIdFor(string queryId)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"obc-query-receipt\n{queryId}")));

    /// <summary>When the query of a receipt record ran, or null for any other record. Throws <see cref="JsonException"/> on invalid JSON.</summary>
    public static DateTimeOffset? ReadExecutedAt(byte[] record)
    {
        using var doc = JsonDocument.Parse(record);
        return GetString(doc.RootElement, "type") == Type && doc.RootElement.TryGetProperty("data", out var data)
            ? ParseTime(GetString(data, "executedAt"))
            : null;
    }

    private static DateTimeOffset? ParseTime(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
