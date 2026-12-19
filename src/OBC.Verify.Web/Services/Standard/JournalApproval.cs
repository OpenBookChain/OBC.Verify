using System.Globalization;
using System.Text.Json;

namespace OBC.Verify.Web.Services.Standard;

/// <summary>Who approved a journal and where, as the publisher declares it. Only <c>obc.journal/3</c> can name a <see cref="Source"/>.</summary>
public sealed record JournalApproval(string? ApprovedBy, DateTime? ApprovedAt, string? Source, string? Reference)
{
    public const string DocumentType = "journal";

    /// <summary>Null when the journal names neither an approver nor a partner platform.</summary>
    public static JournalApproval? Read(JsonElement data)
    {
        var approvedBy = GetString(data, "ApprovedUserName");
        var source = GetString(data, "ApprovalSource");
        if (approvedBy is null && source is null) return null;

        DateTime? approvedAt = DateTimeOffset.TryParse(GetString(data, "ApprovedDate"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed.UtcDateTime : null;
        return new JournalApproval(approvedBy, approvedAt, source, GetString(data, "ExternalApprovalRef"));
    }

    private static string? GetString(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
