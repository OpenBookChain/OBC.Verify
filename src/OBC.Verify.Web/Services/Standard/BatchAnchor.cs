using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OBC.Verify.Web.Models;
using OBC.Verify.Web.Services.Solana;
using Solnet.Wallet;

namespace OBC.Verify.Web.Services.Standard;

/// <summary>One leaf of a batch: a record version, or padding (<paramref name="Pad"/>, the leaf hash itself).</summary>
public sealed record BatchLeaf(string? DocumentId, long Number, string? Hash, string? PreviousHash, string? Pad = null)
{
    public bool IsPadding => Pad is not null;
}

/// <summary>A proof file (v4 section 5), already checked to fold to <paramref name="Root"/>.</summary>
public sealed record BatchProof(string DocumentId, long Number, string Hash, string? PreviousHash, string Root);

public sealed record BatchIndexVersion(long Number, string Hash);

/// <summary>A valid batch transaction (v4 section 3).</summary>
public sealed record BatchTransaction(string Signature, string Root, string? PreviousRoot, ulong Slot, long? BlockTime);

/// <summary>
/// The v4 batch anchor rules (standards/v4/README.md): the batch lookup key, the Merkle tree, the three off-chain files
/// and the shape of a batch transaction. None of the files is trusted: each is checked here, and the root against the chain.
/// </summary>
public static class BatchAnchor
{
    public const string Version = "4";
    public const string LookupPrefix = "obc-batch";
    public const string SystemProgramId = "11111111111111111111111111111111";
    public const string ComputeBudgetProgramId = "ComputeBudget111111111111111111111111111111";

    /// <summary>A path this long would need 2^64 leaves.</summary>
    private const int MaxPathLength = 64;

    /// <summary>Section 3.2: the address every batch transaction of <paramref name="publisher"/> is listed under.</summary>
    public static string DeriveLookupKey(string publisher)
    {
        if (!PublicKey.IsValid(publisher))
        {
            throw new ArgumentException($"'{publisher}' is not a valid public key.", nameof(publisher));
        }

        return new PublicKey(SHA256.HashData([.. Encoding.UTF8.GetBytes(LookupPrefix), .. new PublicKey(publisher).KeyBytes])).Key;
    }

    /// <summary>Section 6: the key index is named by the document lookup key k in lowercase hex.</summary>
    public static string IndexName(string publisher, string documentId)
        => $"{Convert.ToHexStringLower(new PublicKey(DocumentLookupKey.Derive(publisher, documentId)).KeyBytes)}.index";

    public static string ProofName(string hash) => $"{hash}.proof";

    public static string ManifestName(string root) => $"{root}.batch";

    // Section 4.1
    public static byte[] Leaf(string documentId, long number, string hash, string? previousHash)
        => SHA256.HashData([0x00, .. Encoding.UTF8.GetBytes(
            $"{documentId}\n{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n{hash}\n{previousHash}")]);

    public static byte[] Node(byte[] left, byte[] right) => SHA256.HashData([0x01, .. left, .. right]);

    /// <summary>Section 4.2: the RFC 6962 Merkle tree hash.</summary>
    public static byte[] Root(IReadOnlyList<byte[]> leaves)
    {
        if (leaves.Count == 0)
        {
            throw new ArgumentException("A batch has at least one leaf.", nameof(leaves));
        }

        // Level by level, an odd last node moving up unchanged: the same tree as splitting at the largest power of two
        var level = leaves.ToList();
        while (level.Count > 1)
        {
            var next = new List<byte[]>((level.Count + 1) / 2);
            for (var i = 0; i < level.Count; i += 2)
            {
                next.Add(i + 1 < level.Count ? Node(level[i], level[i + 1]) : level[i]);
            }
            level = next;
        }

        return level[0];
    }

    /// <summary>
    /// Reads a proof file and folds its path (section 8, steps 2 and 3). Throws <see cref="FormatException"/> when it is
    /// not a proof for <paramref name="hash"/> or doesn't give the root it names.
    /// </summary>
    public static BatchProof ReadProof(byte[] content, string hash)
    {
        using var doc = ParseFile(content, "proof");
        var root = doc.RootElement;

        if (GetString(root, "h") != hash)
        {
            throw new FormatException("the proof is for another record ('h').");
        }

        var (documentId, number, previousHash) = ReadIdentity(root);
        var batchRoot = GetHash(root, "r") ?? throw new FormatException("'r' is not a SHA-256 hash.");
        if (!root.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.Array || path.GetArrayLength() > MaxPathLength)
        {
            throw new FormatException("'path' is missing, not an array or too long.");
        }

        var node = Leaf(documentId, number, hash, previousHash);
        foreach (var step in path.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object || GetHash(step, "h") is not { } sibling)
            {
                throw new FormatException("a 'path' step has no valid hash.");
            }

            node = GetString(step, "s") switch
            {
                "l" => Node(Convert.FromHexString(sibling), node),
                "r" => Node(node, Convert.FromHexString(sibling)),
                _ => throw new FormatException("a 'path' step has no side ('l' or 'r').")
            };
        }

        return Convert.ToHexStringLower(node) == batchRoot
            ? new BatchProof(documentId, number, hash, previousHash, batchRoot)
            : throw new FormatException($"the path doesn't lead to the root it names ({batchRoot}).");
    }

    /// <summary>Reads a key index (section 6). Its file name already fixes d, so d only has to match.</summary>
    public static IReadOnlyList<BatchIndexVersion> ReadIndex(byte[] content, string documentId)
    {
        using var doc = ParseFile(content, "key index");
        var root = doc.RootElement;
        if (GetString(root, "d") != documentId)
        {
            throw new FormatException("the key index is for another document ('d').");
        }
        if (!root.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("'versions' is missing or not an array.");
        }

        return versions.EnumerateArray()
            .Select(v => v.ValueKind == JsonValueKind.Object && GetHash(v, "h") is { } h
                ? new BatchIndexVersion(GetNumber(v), h)
                : throw new FormatException("a version has no valid hash."))
            .OrderBy(v => v.Number)
            .ToList();
    }

    /// <summary>Reads a batch manifest (section 7) and rebuilds the tree, which must give <paramref name="batchRoot"/>.</summary>
    public static IReadOnlyList<BatchLeaf> ReadManifest(byte[] content, string batchRoot)
    {
        using var doc = ParseFile(content, "batch manifest");
        var root = doc.RootElement;
        if (GetString(root, "r") != batchRoot)
        {
            throw new FormatException("the manifest is for another batch ('r').");
        }
        if (!root.TryGetProperty("leaves", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
        {
            throw new FormatException("'leaves' is missing or empty.");
        }

        var leaves = new List<BatchLeaf>();
        var hashes = new List<byte[]>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("a leaf is not an object.");
            }

            if (item.TryGetProperty("pad", out _))
            {
                var pad = GetHash(item, "pad") ?? throw new FormatException("'pad' is not a 32-byte hash.");
                leaves.Add(new BatchLeaf(null, 0, null, null, pad));
                hashes.Add(Convert.FromHexString(pad));
                continue;
            }

            var hash = GetHash(item, "h") ?? throw new FormatException("a leaf has no valid 'h'.");
            var (documentId, number, previousHash) = ReadIdentity(item);
            leaves.Add(new BatchLeaf(documentId, number, hash, previousHash));
            hashes.Add(Leaf(documentId, number, hash, previousHash));
        }

        return Convert.ToHexStringLower(Root(hashes)) == batchRoot
            ? leaves
            : throw new FormatException("its leaves don't rebuild to the batch root.");
    }

    /// <summary>Returns the problems with a v4 memo (section 3). Empty when valid.</summary>
    public static List<string> ValidateMemo(OnChainMemo memo)
    {
        var errors = new List<string>();
        if (!MemoParser.IsHash(memo.Root)) errors.Add("'r' must be a 64-char lowercase hex SHA-256.");
        if (memo.PreviousHash is not null && !MemoParser.IsHash(memo.PreviousHash)) errors.Add("'p' must be a 64-char lowercase hex SHA-256.");
        if (memo.ExtraFields is { Count: > 0 } extra) errors.Add($"A v4 memo has no other keys than v, r and p (found: {string.Join(", ", extra.Keys)}).");
        return errors;
    }

    /// <summary>
    /// Section 3.1: one p-memo instruction signed by the publisher, one 0-lamport transfer from it to its batch lookup
    /// key, and nothing else but compute budget instructions. Returns the problems, empty when valid.
    /// </summary>
    public static List<string> ValidateTransaction(ChainTransaction tx, string publisher)
    {
        var errors = new List<string>();
        if (tx.Error is not null) errors.Add("The transaction failed on-chain.");
        if (tx.MemoProgramId != MemoExtractor.PMemoProgramId) errors.Add("The memo is not a p-memo instruction.");
        if (!tx.MemoSigners.Contains(publisher)) errors.Add($"The memo is not signed by {publisher}.");
        if (tx.Instructions is not { } instructions)
        {
            errors.Add("The transaction's instructions could not be read.");
            return errors;
        }

        var lookupKey = DeriveLookupKey(publisher);
        var memos = instructions.Count(i => MemoExtractor.MemoProgramIds.Contains(i.ProgramId));
        var transfers = instructions.Count(i => IsLookupTransfer(i, publisher, lookupKey));
        var other = instructions.Count(i => i.ProgramId != ComputeBudgetProgramId) - memos - transfers;

        if (memos != 1) errors.Add($"The transaction has {memos} memo instructions instead of one.");
        if (transfers != 1) errors.Add($"The transaction has no single 0-lamport transfer to the batch lookup key {lookupKey}.");
        if (other > 0) errors.Add("The transaction has instructions that don't belong in a batch.");
        return errors;
    }

    /// <summary>The batch a transaction anchors for <paramref name="publisher"/>, or null when it isn't a valid one.</summary>
    public static BatchTransaction? ReadTransaction(ChainTransaction? tx, string publisher)
    {
        if (tx?.Memo is null || ValidateTransaction(tx, publisher).Count > 0)
        {
            return null;
        }

        OnChainMemo memo;
        try
        {
            memo = MemoParser.Parse(tx.Memo);
        }
        catch (FormatException)
        {
            return null;
        }

        return memo.Version == Version && ValidateMemo(memo).Count == 0
            ? new BatchTransaction(tx.Signature, memo.Root!, memo.PreviousHash, tx.Slot, tx.BlockTime)
            : null;
    }

    /// <summary>System.Transfer: instruction 2 (u32 LE), then the lamports (u64 LE).</summary>
    private static bool IsLookupTransfer(ChainInstruction instruction, string publisher, string lookupKey)
        => instruction.ProgramId == SystemProgramId
           && instruction.Data is [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
           && instruction.Accounts is [var from, var to]
           && from == publisher
           && to == lookupKey;

    private static JsonDocument ParseFile(byte[] content, string what)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(content);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"the {what} is not valid JSON: {ex.Message}", ex);
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.Number
            && version.TryGetInt32(out var v)
            && v == 4)
        {
            return doc;
        }

        doc.Dispose();
        throw new FormatException($"the {what} is not a version 4 file.");
    }

    /// <summary>d, n and p, where p is present exactly when n > 1.</summary>
    private static (string DocumentId, long Number, string? PreviousHash) ReadIdentity(JsonElement element)
    {
        var documentId = GetString(element, "d");
        if (string.IsNullOrEmpty(documentId) || Encoding.UTF8.GetByteCount(documentId) > 128)
        {
            throw new FormatException("'d' is missing or longer than 128 bytes.");
        }

        var number = GetNumber(element);
        var hasPrevious = element.TryGetProperty("p", out _);
        var previousHash = hasPrevious ? GetHash(element, "p") ?? throw new FormatException("'p' is not a SHA-256 hash.") : null;
        if (hasPrevious != (number > 1))
        {
            throw new FormatException("'p' must be present exactly when n > 1.");
        }

        return (documentId, number, previousHash);
    }

    private static long GetNumber(JsonElement element)
        => element.TryGetProperty("n", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var number) && number >= 1
            ? number
            : throw new FormatException("'n' is missing or not a positive integer.");

    private static string? GetHash(JsonElement element, string name)
        => GetString(element, name) is { } value && MemoParser.IsHash(value) ? value : null;

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
