using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OBC.Verify.Web.Services;
using OBC.Verify.Web.Services.Standard;
using Solnet.Wallet;
using Xunit;

namespace OBC.Verify.Web.Tests;

/// <summary>
/// Keeps standards/v3/types/query-receipt/1 in step with the code: the document id and key index vectors must hold, and
/// receipt records must validate against the published schema. The queryId algorithm itself is tested where receipts
/// are made (OBC FinAI).
/// </summary>
public class QueryReceiptStandardTests
{
    [Fact]
    public void Receipt_record_validates()
    {
        var result = EnvelopeValidator.Validate(Encoding.UTF8.GetBytes(Envelope(
            """{"queryId":"0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac","algorithm":"obc-finai-receipt-v1","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00.123Z"}""")));

        Assert.True(result.EnvelopeValid, string.Join("; ", result.EnvelopeErrors));
        Assert.True(result.TypeRecognized);
        Assert.True(result.DataValidated);
        Assert.Empty(result.DataErrors);
    }

    private const string Publisher = "DPVzN6gC9uQVmD1JEXmnEfG3rStwFGpotVhAoSVAtLM5";

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac",
        "240601d28cb8672192f5ffc0dc2cddae9a89a3976a1372535647dfb7020aa61f",
        "9ba5afb406efe8de6795e2f7b556c7bae771c32a45ad02b8b6ad0ffb7d9334bd")]
    [InlineData("fedcba9876543210fedcba987654321007bbaa3c9803a844a48265203b109a98",
        "1d4a4e102d0b0cac6a19a9e909d7443a28f3ebffae42b501de141b6e5b671122",
        "68ca387a4c6d3c122343c97b99c24e4694177b206e264f2b55b89187f447f4a5")]
    public void Document_id_and_key_index_vectors_hold(string queryId, string expectedD, string expectedIndexName)
    {
        // Receipt README section 2; v4 README section 6 (the index file is named by k in lowercase hex).
        var d = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("obc-query-receipt\n" + queryId)));
        var k = new PublicKey(DocumentLookupKey.Derive(Publisher, d)).KeyBytes;

        Assert.Equal(expectedD, d);
        Assert.Equal(expectedIndexName, Convert.ToHexStringLower(k));
    }

    [Theory]
    [InlineData("content field missing", "userId")]
    [InlineData("content field unknown", null)]
    public void Incomplete_or_extended_content_is_reported(string @case, string? drop)
    {
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            RecordData(Vectors1QueryId, null, "SELECT 1", "one row", """[{"x":1}]""", false))!;
        var content = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(data["content"].GetRawText())!;
        if (drop is null)
        {
            content["extra"] = JsonSerializer.SerializeToElement("x");
        }
        else
        {
            content.Remove(drop);
        }

        data["content"] = JsonSerializer.SerializeToElement(content);

        var result = EnvelopeValidator.Validate(Encoding.UTF8.GetBytes(Envelope(JsonSerializer.Serialize(data))));
        Assert.True(result.EnvelopeValid, @case);
        Assert.NotEmpty(result.DataErrors);
    }

    private const string Vectors1QueryId = "0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac";

    private static string RecordData(string queryId, string? dataReference, string query, string summary, string payload, bool plain)
    {
        var data = new Dictionary<string, object>
        {
            ["queryId"] = queryId,
            ["algorithm"] = "obc-finai-receipt-v1",
            ["originOrganizationId"] = 7,
            ["executedAt"] = "2025-12-02T00:00:00.123Z",
        };
        if (dataReference is not null)
        {
            data["dataReference"] = dataReference;
        }

        data["content"] = new Dictionary<string, object>
        {
            ["userId"] = "user-1",
            ["toolName"] = "SqlPlugin-execute_sql",
            ["query"] = query,
            ["summary"] = summary,
            ["resultPayload"] = payload,
            ["rowCount"] = 1,
            ["isPlainPostgresMcp"] = plain,
        };
        return JsonSerializer.Serialize(data);
    }

    [Fact]
    public void Receipt_without_origin_validates()
    {
        // Receipts made before origins were recorded hash an empty origin (README section 2.1).
        var result = EnvelopeValidator.Validate(Encoding.UTF8.GetBytes(Envelope(
            """{"queryId":"0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac","algorithm":"obc-finai-receipt-v1","executedAt":"2025-12-02T00:00:00.123Z"}""")));

        Assert.True(result.DataValidated);
        Assert.Empty(result.DataErrors);
    }

    [Theory]
    [InlineData("no queryId", """{"algorithm":"obc-finai-receipt-v1","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00.123Z"}""")]
    [InlineData("bare GUID", """{"queryId":"0123456789abcdef0123456789abcdef","algorithm":"obc-finai-receipt-v1","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00.123Z"}""")]
    [InlineData("other algorithm", """{"queryId":"0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac","algorithm":"other","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00.123Z"}""")]
    [InlineData("no milliseconds", """{"queryId":"0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac","algorithm":"obc-finai-receipt-v1","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00Z"}""")]
    [InlineData("unknown field", """{"queryId":"0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac","algorithm":"obc-finai-receipt-v1","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00.123Z","result":"[]"}""")]
    public void Invalid_receipt_data_is_reported(string @case, string data)
    {
        var result = EnvelopeValidator.Validate(Encoding.UTF8.GetBytes(Envelope(data)));

        Assert.True(result.EnvelopeValid, string.Join("; ", result.EnvelopeErrors));
        Assert.NotEmpty(result.DataErrors);
    }

    private static string Envelope(string data) =>
        $$"""{"version":3,"type":"query-receipt","schema":"obc.query-receipt/1","data":{{data}}}""";

    /// <summary>Records exactly as OBC builds them (OBC#82), so the two implementations can't drift apart unnoticed.</summary>
    [Theory]
    [InlineData(ObcBuiltWithContent)]
    [InlineData(ObcBuiltWithoutContent)]
    public void RecordBuiltByObc_Validates(string record)
    {
        var result = EnvelopeValidator.Validate(Encoding.UTF8.GetBytes(record));

        Assert.True(result.EnvelopeValid, string.Join("; ", result.EnvelopeErrors));
        Assert.True(result.TypeRecognized);
        Assert.True(result.DataValidated);
        Assert.Empty(result.DataErrors);
    }

    private const string ObcBuiltWithContent = """{"version":3,"type":"query-receipt","schema":"obc.query-receipt/1","status":"active","data":{"queryId":"fedcba9876543210fedcba987654321007bbaa3c9803a844a48265203b109a98","algorithm":"obc-finai-receipt-v1","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00.123Z","dataReference":"sync:42","content":{"userId":"user-1","toolName":"SqlPlugin-execute_sql","query":"SELECT \u0027caf\u00E9\u0027 AS name","summary":"accents: caf\u00E9 \uD83D\uDE00","resultPayload":"[{\u0022name\u0022:\u0022caf\u00E9\u0022}]","rowCount":1,"isPlainPostgresMcp":true}}}""";

    private const string ObcBuiltWithoutContent = """{"version":3,"type":"query-receipt","schema":"obc.query-receipt/1","status":"active","data":{"queryId":"0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac","algorithm":"obc-finai-receipt-v1","originOrganizationId":7,"executedAt":"2025-12-02T00:00:00.123Z"}}""";
}
