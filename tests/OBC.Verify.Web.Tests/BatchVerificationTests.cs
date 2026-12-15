using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OBC.Verify.Web.Models;
using OBC.Verify.Web.Services;
using OBC.Verify.Web.Services.Solana;
using OBC.Verify.Web.Services.Standard;

namespace OBC.Verify.Web.Tests;

/// <summary>v4 batch anchors (standards/v4/README.md): the vectors of the standard, then records verified end to end.</summary>
public class BatchVerificationTests
{
    private const string P = TestData.Publisher;
    private readonly FakeSolanaReader _reader = new();
    private readonly FakeFetcher _fetcher = new();

    public BatchVerificationTests()
        => _reader.SetLocation(P, $$"""{"v":1,"s":1,"b":["{{TestData.Base}}"]}""");

    private VerificationService Service(ChainScanOptions? options = null)
        => new(_reader, _fetcher, NullLogger<VerificationService>.Instance, options);

    private Task<VerificationResult> VerifyRecord(string hash) => Service().VerifyBatchedRecordAsync(hash, P, SolanaNetwork.Devnet);

    // ---- Standard vectors (sections 3.2, 5, 6, 7 and 12) ----

    [Fact]
    public void Lookup_key_and_index_names_match_the_vectors()
    {
        Assert.Equal("9ng5A32mJMBEegwpvZHfZV3cod9qwx36Vt21hqrg1ceY", BatchAnchor.DeriveLookupKey(P));
        Assert.Equal("9ba5afb406efe8de6795e2f7b556c7bae771c32a45ad02b8b6ad0ffb7d9334bd.index",
            BatchAnchor.IndexName(P, "240601d28cb8672192f5ffc0dc2cddae9a89a3976a1372535647dfb7020aa61f"));
    }

    [Theory]
    [InlineData(1, "d3165049eab7726424618c2448289fe766214071b862906aab19ee7a7ba4575d")]
    [InlineData(2, "93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b")]
    [InlineData(3, "6b83c5110115da3815f6f920deb23a4ac78b3ae7e31592460c09aedf0e0bbe01")]
    [InlineData(5, "a01996cd03d25bcb99ab95a9715f282c9158b224688c4dd5436be22a44cbed31")]
    [InlineData(8, "dbd3cb4289153ebc926983440b96ff5244b0919b328f7f967514b41907d3ca52")]
    public void Roots_match_the_vectors(int count, string expected)
    {
        var leaves = Enumerable.Range(0, count)
            .Select(i => BatchAnchor.Leaf($"doc-{i}", i % 3 == 0 ? 2 : 1, Sha($"h{i}"), i % 3 == 0 ? Sha($"p{i}") : null))
            .ToList();

        Assert.Equal(expected, Convert.ToHexStringLower(BatchAnchor.Root(leaves)));
    }

    [Fact]
    public void Section_5_proof_and_section_7_manifest_are_accepted()
    {
        const string hash = "f998fe06afa0cfbe73e0449dc2b1698309e1b5714960f027b2858312b152c275";
        var proof = BatchAnchor.ReadProof(Encoding.UTF8.GetBytes($$"""
            {"version":4,"h":"{{hash}}","d":"doc-2","n":1,
             "r":"a01996cd03d25bcb99ab95a9715f282c9158b224688c4dd5436be22a44cbed31",
             "path":[{"s":"r","h":"7065ee1db5fb84b2109494e3989db13872e37a692dc64c3f9d1e0c903523e037"},
                     {"s":"l","h":"93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b"},
                     {"s":"r","h":"1d8c435804c0ebded73d4e0e6d2133cbbd4d27ee15e2e58db7f75f357e8e3a18"}]}
            """), hash);
        Assert.Equal(("doc-2", 1), (proof.DocumentId, proof.Number));

        const string root = "93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b";
        var leaves = BatchAnchor.ReadManifest(Encoding.UTF8.GetBytes($$"""
            {"version":4,"r":"{{root}}","leaves":[
              {"d":"doc-0","n":2,"h":"db87cee52504ca5732bad49ddb1d5b8551c011c1891996d58aacae47f66585ed","p":"169b5b823c62b64ca7e5f8456a13c8d5d06f4ece522a58bc2b8a784dcf3609b0"},
              {"d":"doc-1","n":1,"h":"33112ee14ee469c3eb52fe90322ec81dd404a0093d565a6d71ce77cbc8124e3b"}]}
            """), root);
        Assert.Equal(2, leaves.Count);
    }

    // ---- Records ----

    [Fact]
    public async Task Record_in_a_batch_verifies()
    {
        var receipt = Receipt();
        var batch = Publish([Doc("a", TestData.Envelope()), ReceiptDoc(receipt), Doc("c", """{"version":3,"type":"invoice","schema":"obc.invoice/1","data":{"x":1}}""")], pads: 1);

        foreach (var hash in batch.Hashes)
        {
            var result = await VerifyRecord(hash);

            Assert.True(result.IsVerified, result.ErrorMessage);
            Assert.Equal(batch.Signature, result.TransactionId);
            Assert.Equal(batch.Root, result.Batch!.Root);
            Assert.NotNull(result.BlockTime);
            Assert.Equal($"{TestData.Base}/{hash}.json", result.FileUrl);
            Assert.Equal($"{TestData.Base}/{hash}.proof.json", result.Batch.ProofUrl);
        }

        // A journal can get a later version that the chain doesn't list; a receipt can't
        Assert.False((await VerifyRecord(batch.Hashes[0])).Chain!.ScanComplete);
        Assert.Null((await VerifyRecord(batch.Hashes[1])).Chain);
    }

    [Fact]
    public async Task Record_is_not_anchored_until_its_batch_is_on_chain()
    {
        var batch = Publish([ReceiptDoc(Receipt())], send: false);

        var result = await VerifyRecord(batch.Hashes[0]);

        Assert.False(result.IsVerified);
        Assert.Equal(VerificationFailureKind.NotAnchored, result.FailureKind);
    }

    [Fact]
    public async Task Changed_record_or_proof_fails()
    {
        var batch = Publish([ReceiptDoc(Receipt()), Doc("b", TestData.Envelope())]);
        var recordUrl = $"{TestData.Base}/{batch.Hashes[0]}.json";
        var original = _fetcher.Files[recordUrl];

        _fetcher.Files[recordUrl] = TestData.Bytes("{}");
        Assert.Equal(VerificationFailureKind.HashMismatch, (await VerifyRecord(batch.Hashes[0])).FailureKind);

        _fetcher.Files[recordUrl] = original;
        var proofUrl = $"{TestData.Base}/{batch.Hashes[0]}.proof.json";
        _fetcher.Files[proofUrl] = TestData.Bytes(Encoding.UTF8.GetString(_fetcher.Files[proofUrl]).Replace("\"n\":1", "\"n\":2,\"p\":\"" + new string('a', 64) + "\""));
        var result = await VerifyRecord(batch.Hashes[0]);
        Assert.False(result.IsVerified);
        Assert.Contains("doesn't lead to the root", result.ErrorMessage);
    }

    [Fact]
    public async Task Self_made_proof_for_a_root_nobody_anchored_fails()
    {
        Publish([Doc("a", TestData.Envelope())]);
        var forged = Publish([ReceiptDoc(Receipt())], send: false, previous: null);
        // Someone else sends the forged root, and lists it under the publisher's batch lookup key
        Send(TestData.OtherWallet, forged.Root, null, listUnder: BatchAnchor.DeriveLookupKey(P));

        Assert.Equal(VerificationFailureKind.NotAnchored, (await VerifyRecord(forged.Hashes[0])).FailureKind);
    }

    [Fact]
    public async Task Replay_uses_the_earliest_transaction_and_is_reported()
    {
        var batch = Publish([Doc("a", TestData.Envelope())]);
        var replay = Send(P, batch.Root, null);

        var result = await VerifyRecord(batch.Hashes[0]);

        Assert.True(result.IsVerified, result.ErrorMessage);
        Assert.Equal(batch.Signature, result.TransactionId);
        Assert.Contains(result.Warnings, w => w.StartsWith("Replay") && w.Contains(replay));
    }

    [Fact]
    public async Task Fork_is_reported()
    {
        var batch = Publish([Doc("a", TestData.Envelope())]);
        var fork = Publish([Doc("b", TestData.Envelope(extra: ",\"sourceModifiedAt\":\"2026-10-01T00:00:00Z\""))]);

        var result = await VerifyRecord(batch.Hashes[0]);

        Assert.True(result.IsVerified, result.ErrorMessage);
        Assert.Contains(result.Warnings, w => w.StartsWith("Fork") && w.Contains(fork.Signature!));
    }

    [Fact]
    public async Task Later_batched_version_is_found_through_the_key_index()
    {
        var first = Publish([Doc("a", TestData.Envelope())]);
        var second = Publish(
            [Doc("a", """{"version":3,"type":"journal","schema":"obc.journal/2","status":"voided","reason":"duplicate","data":{}}""", 2, first.Hashes[0])],
            previous: first.Root,
            indexVersions: [(1, first.Hashes[0])]);

        var old = await VerifyRecord(first.Hashes[0]);
        Assert.True(old.IsVerified, old.ErrorMessage);
        Assert.Equal(second.Signature, old.Chain!.Latest!.Signature);
        Assert.True(old.Chain.LatestIsVoided);

        var latest = await VerifyRecord(second.Hashes[0]);
        Assert.True(latest.IsVerified, latest.ErrorMessage);
        Assert.Equal(first.Signature, latest.Chain!.Previous!.Signature);
        Assert.Null(latest.Chain.Latest);
    }

    [Fact]
    public async Task Receipt_search_starts_when_its_query_ran_and_caches_what_it_read()
    {
        var old = Enumerable.Range(0, 30).Select(i => Send(P, Sha($"old{i}"), null, blockTime: 1_600_000_000 + i)).ToList();
        var batch = Publish([ReceiptDoc(Receipt())]);
        for (var i = 0; i < 30; i++) Send(P, Sha($"new{i}"), null);
        var service = Service();

        Assert.True((await service.VerifyBatchedRecordAsync(batch.Hashes[0], P, SolanaNetwork.Devnet)).IsVerified);
        Assert.Equal(1, _reader.TransactionReads);

        Assert.True((await service.VerifyBatchedRecordAsync(batch.Hashes[0], P, SolanaNetwork.Devnet)).IsVerified);
        Assert.Equal(1, _reader.TransactionReads);
        Assert.Equal(30, old.Count);
    }

    [Fact]
    public async Task Receipt_older_than_one_lookup_can_list_is_found_by_the_next_ones()
    {
        var receipt = Receipt();
        var batch = Publish([ReceiptDoc(receipt)]);
        // Anyone can list transactions under the lookup key
        var bk = BatchAnchor.DeriveLookupKey(P);
        var time = receipt.TimestampUtc.ToUnixTimeSeconds() + 100_000;
        for (var i = 0; i < 2_500; i++) _reader.AddHistory(bk, new ChainSignature($"spam{i}", 5000 + (ulong)i, time + i, Failed: true, null));
        var service = Service(new ChainScanOptions { MaxBatchListPages = 1 });

        var kinds = new List<VerificationFailureKind>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            kinds.Add((await service.VerifyBatchedRecordAsync(batch.Hashes[0], P, SolanaNetwork.Devnet)).FailureKind);
        }
        Assert.Equal([VerificationFailureKind.Inconclusive, VerificationFailureKind.Inconclusive, VerificationFailureKind.None], kinds);

        // A newer batch is still found once the older history is cached
        var later = Publish([Doc("z", TestData.Envelope())], previous: batch.Root);
        Assert.True((await service.VerifyBatchedRecordAsync(later.Hashes[0], P, SolanaNetwork.Devnet)).IsVerified);
        // and one lookup normally lists all of it
        Assert.True((await Service().VerifyBatchedRecordAsync(batch.Hashes[0], P, SolanaNetwork.Devnet)).IsVerified);
    }

    [Fact]
    public async Task Search_that_hits_its_limit_is_inconclusive_and_goes_on_next_time()
    {
        var batch = Publish([Doc("a", TestData.Envelope())]);
        for (var i = 0; i < 5; i++) Send(P, Sha($"newer{i}"), null);
        var service = Service(new ChainScanOptions { MaxBatchReads = 3 });

        Assert.Equal(VerificationFailureKind.Inconclusive, (await service.VerifyBatchedRecordAsync(batch.Hashes[0], P, SolanaNetwork.Devnet)).FailureKind);
        Assert.True((await service.VerifyBatchedRecordAsync(batch.Hashes[0], P, SolanaNetwork.Devnet)).IsVerified);
    }

    // ---- Batch transactions ----

    [Fact]
    public async Task Batch_transaction_verifies_with_and_without_a_manifest()
    {
        var silent = Publish([Doc("a", TestData.Envelope())]);
        var result = await Service().VerifyAsync(silent.Signature!, SolanaNetwork.Devnet);
        Assert.True(result.IsVerified, result.ErrorMessage);
        Assert.Null(result.Batch!.ManifestUrl);
        Assert.Equal([TestData.Base], result.StorageLocations);
        Assert.Empty(result.Warnings);

        var listed = Publish([ReceiptDoc(Receipt())], pads: 3, manifest: true, previous: silent.Root);
        result = await Service().VerifyAsync(listed.Signature!, SolanaNetwork.Devnet);
        Assert.True(result.IsVerified, result.ErrorMessage);
        Assert.Equal(silent.Root, result.Batch!.PreviousRoot);
        Assert.Equal(listed.Hashes[0], Assert.Single(result.Batch.Leaves, l => !l.IsPadding).Hash);

        _fetcher.Files[$"{TestData.Base}/{listed.Root}.batch.json"] =
            TestData.Bytes($$"""{"version":4,"r":"{{listed.Root}}","leaves":[{"pad":"{{new string('a', 64)}}"}]}""");
        result = await Service().VerifyAsync(listed.Signature!, SolanaNetwork.Devnet);
        Assert.True(result.IsVerified);
        Assert.Empty(result.Batch!.Leaves);
        Assert.Contains(result.Warnings, w => w.Contains("manifest was ignored"));
    }

    [Theory]
    [InlineData("extra instruction")]
    [InlineData("no transfer")]
    [InlineData("lamports")]
    [InlineData("extra key")]
    public async Task Transaction_that_is_not_shaped_like_a_batch_fails(string problem)
    {
        var signature = Send(P, Sha("root"), null);
        var tx = _reader.Transactions[signature];
        var instructions = tx.Instructions!.ToList();
        switch (problem)
        {
            case "extra instruction": instructions.Add(new ChainInstruction(TestData.OtherWallet, [], [])); break;
            case "no transfer": instructions.RemoveAll(i => i.ProgramId == BatchAnchor.SystemProgramId); break;
            case "lamports": instructions[^1] = instructions[^1] with { Data = [2, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0] }; break;
            case "extra key": tx = tx with { Memo = $$"""{"v":"4","r":"{{Sha("root")}}","h":"x"}""" }; break;
        }
        _reader.Transactions[signature] = tx with { Instructions = instructions };

        var result = await Service().VerifyAsync(signature, SolanaNetwork.Devnet);

        Assert.False(result.IsVerified);
        Assert.Equal(VerificationFailureKind.InvalidMemo, result.FailureKind);
    }

    // ---- A publisher ----

    private sealed record BatchDoc(string D, string Content, int N = 1, string? Previous = null);

    private sealed record PublishedBatch(string Root, string? Signature, List<string> Hashes);

    private static BatchDoc Doc(string d, string content, int n = 1, string? previous = null) => new(d, content, n, previous);

    /// <summary>A receipt as far as the verifier sees it: its queryId and when its query ran.</summary>
    private sealed record TestReceipt(string QueryId, DateTimeOffset TimestampUtc);

    private static BatchDoc ReceiptDoc(TestReceipt receipt)
        => new(QueryReceiptRecord.DocumentIdFor(receipt.QueryId), JsonSerializer.Serialize(new
        {
            version = 3,
            type = "query-receipt",
            schema = "obc.query-receipt/1",
            data = new
            {
                queryId = receipt.QueryId,
                algorithm = "obc-finai-receipt-v1",
                originOrganizationId = 7,
                executedAt = receipt.TimestampUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
            }
        }));

    private static TestReceipt Receipt()
        => new("0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac", DateTimeOffset.FromUnixTimeMilliseconds(1_790_000_000_123));

    private string Store(string content)
    {
        var bytes = TestData.Bytes(content);
        var hash = TestData.Sha256(bytes);
        _fetcher.Files[$"{TestData.Base}/{hash}.json"] = bytes;
        return hash;
    }

    private PublishedBatch Publish(
        List<BatchDoc> docs, int pads = 0, bool manifest = false, bool send = true, string? previous = null, (int N, string H)[]? indexVersions = null)
    {
        var hashes = docs.Select(d => Store(d.Content)).ToList();
        var leaves = docs.Select((d, i) => BatchAnchor.Leaf(d.D, d.N, hashes[i], d.Previous))
            .Concat(Enumerable.Range(0, pads).Select(i => Convert.FromHexString(Sha($"pad{i}{docs[0].D}"))))
            .ToList();
        var root = Convert.ToHexStringLower(BatchAnchor.Root(leaves));

        for (var i = 0; i < docs.Count; i++)
        {
            var path = string.Join(",", AuditPath(i, leaves).Select(s => $$"""{"s":"{{s.Side}}","h":"{{Convert.ToHexStringLower(s.Sibling)}}"}"""));
            var identity = $"\"d\":\"{docs[i].D}\",\"n\":{docs[i].N}{(docs[i].Previous is { } p ? $",\"p\":\"{p}\"" : "")}";
            _fetcher.Files[$"{TestData.Base}/{hashes[i]}.proof.json"] =
                TestData.Bytes($$"""{"version":4,"h":"{{hashes[i]}}",{{identity}},"r":"{{root}}","path":[{{path}}]}""");
            var versions = (indexVersions ?? []).Append((docs[i].N, hashes[i])).Select(v => $$"""{"n":{{v.Item1}},"h":"{{v.Item2}}"}""");
            _fetcher.Files[$"{TestData.Base}/{BatchAnchor.IndexName(P, docs[i].D)}.json"] =
                TestData.Bytes($$"""{"version":4,"d":"{{docs[i].D}}","versions":[{{string.Join(",", versions)}}]}""");
        }

        if (manifest)
        {
            var items = docs.Select((d, i) => $$"""{"d":"{{d.D}}","n":{{d.N}},"h":"{{hashes[i]}}"}""")
                .Concat(leaves.Skip(docs.Count).Select(l => $$"""{"pad":"{{Convert.ToHexStringLower(l)}}"}"""));
            _fetcher.Files[$"{TestData.Base}/{root}.batch.json"] = TestData.Bytes($$"""{"version":4,"r":"{{root}}","leaves":[{{string.Join(",", items)}}]}""");
        }

        return new PublishedBatch(root, send ? Send(P, root, previous) : null, hashes);
    }

    private string Send(string signer, string root, string? previous, string? listUnder = null, long? blockTime = null)
    {
        var memo = $$"""{"v":"4","r":"{{root}}"{{(previous is null ? "" : $",\"p\":\"{previous}\"")}}}""";
        var lookupKey = listUnder ?? BatchAnchor.DeriveLookupKey(signer);
        // Providers may not fill the memo summary for p-memo
        var signature = _reader.AddMemo(signer, memo, lookupKey: lookupKey, withSummary: false, blockTime: blockTime);
        _reader.Transactions[signature] = _reader.Transactions[signature] with
        {
            Instructions =
            [
                new ChainInstruction(BatchAnchor.ComputeBudgetProgramId, [], [3, 1, 0, 0, 0, 0, 0, 0, 0]),
                new ChainInstruction(MemoExtractor.PMemoProgramId, [signer], TestData.Bytes(memo)),
                new ChainInstruction(BatchAnchor.SystemProgramId, [signer, lookupKey], [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])
            ]
        };
        return signature;
    }

    // As the standard defines it (section 4.3), unlike the level-by-level tree of the code under test
    private static List<(char Side, byte[] Sibling)> AuditPath(int m, List<byte[]> leaves)
    {
        if (leaves.Count == 1) return [];
        var k = 1;
        while (k * 2 < leaves.Count) k *= 2;
        return m < k
            ? [.. AuditPath(m, leaves[..k]), ('r', BatchAnchor.Root(leaves[k..]))]
            : [.. AuditPath(m - k, leaves[k..]), ('l', BatchAnchor.Root(leaves[..k]))];
    }

    private static string Sha(string value) => TestData.Sha256(TestData.Bytes(value));
}
