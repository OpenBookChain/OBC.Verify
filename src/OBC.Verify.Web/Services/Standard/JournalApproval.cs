using System.Globalization;
using System.Text.Json;

namespace OBC.Verify.Web.Services.Standard;

/// <summary>Who approved a journal and where, as the publisher declares it. Only <c>obc.journal/3</c> can name a <see cref="Source"/>.</summary>
public sealed record JournalApproval(string? ApprovedBy, DateTime? ApprovedAt, string? Source, string? Reference)
{
    public const string DocumentType = "journal";

    /// <summary>
    /// A journal with a partner's reference was not approved in OBC, even when it doesn't name the platform.
    /// </summary>
    public bool IsExternal => Source is not null || Reference is not null;

    /// <summary>Null when the journal declares nothing about its approval.</summary>
    public static JournalApproval? Read(JsonElement data)
    {
        var approvedBy = GetString(data, "ApprovedUserName");
        var source = GetString(data, "ApprovalSource");
        var reference = GetString(data, "ExternalApprovalRef");
        DateTime? approvedAt = DateTimeOffset.TryParse(GetString(data, "ApprovedDate"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed.UtcDateTime : null;
        return approvedBy is null && approvedAt is null && source is null && reference is null
            ? null
            : new JournalApproval(approvedBy, approvedAt, source, reference);
    }

    private static string? GetString(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
