using System.Text;
using System.Text.Json;
using OBC.Verify.Web.Models;
using OBC.Verify.Web.Services.Solana;
using OBC.Verify.Web.Services.Standard;
using Solnet.Wallet;

namespace OBC.Verify.Web.Services;

/// <summary>
/// Verifies v4 batch anchors (standards/v4/README.md, section 8), from a batch transaction, from a record's hash
/// or from a document id. Kept out of the upstream file, see docs/UPSTREAM_SYNC.md.
/// </summary>
public partial class VerificationService
{
    /// <summary>Blocks and servers don't agree on the time to the second.</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(10);

    private readonly BatchTransactionCache _batchCache;

    /// <summary>
    /// Verifies a batched record from its hash and its publisher. <see cref="VerificationResult.IsVerified"/> means the
    /// record is authentic and its batch is anchored; <see cref="VerificationResult.TransactionId"/> and
    /// <see cref="VerificationResult.BlockTime"/> are then the batch's.
    /// </summary>
    public async Task<VerificationResult> VerifyBatchedRecordAsync(string hash, string publisher, SolanaNetwork network, CancellationToken ct = default)
    {
        var (result, reader) = StartBatchVerification(publisher, network);
        if (reader is null) return result;
        if (!MemoParser.IsHash(hash))
        {
            return Fail(result, "Validate Hash Format", "The record hash is not a 64-char lowercase hex string.", VerificationFailureKind.InvalidHashFormat);
        }

        var bases = await ResolveLocationsAsync(reader, result, ct);
        return await VerifyBatchedRecordAsync(reader, result, hash, network, bases, resolveChain: true, ct);
    }

    /// <summary>
    /// Finds the latest batched version of a document through its key index (section 6) and verifies it. Null when there
    /// is none to find: the publisher has no location account, its account lists no base, or no base has an index for the
    /// document. Throws when a location or the index couldn't be read, which says nothing about the document.
    /// </summary>
    public async Task<VerificationResult?> VerifyBatchedDocumentAsync(string documentId, string publisher, SolanaNetwork network, CancellationToken ct = default)
    {
        var (result, reader) = StartBatchVerification(publisher, network);
        if (reader is null) throw new ArgumentException(result.ErrorMessage, nameof(publisher));

        var locations = await LocationResolver.ResolveAsync(reader, publisher, ct);
        var versions = await ReadKeyIndexAsync(locations.Bases, publisher, documentId, ct);
        if (versions is null || versions.Count == 0)
        {
            if (locations.Hops.FirstOrDefault(h => h.Error is not null && !h.NotFound) is { } unread)
            {
                throw new InvalidOperationException($"The publisher's storage locations could not be read ({unread.Address}: {unread.Error})");
            }
            if (locations.Bases.Count > 0 && locations.Bases.All(b => LocationAccount.BuildUrl(b, documentId) is null))
            {
                throw new InvalidOperationException("The publisher lists only storage locations this verifier can't open, so it can't look the record up.");
            }
            return null;
        }

        var verified = await VerifyBatchedRecordAsync(reader, result, versions[^1].Hash, network, locations.Bases, resolveChain: false, ct);
        return verified.IsVerified && verified.Batch!.Record!.DocumentId != documentId
            ? Fail(verified, "Check Document Id", "The key index points at a record of another document.", VerificationFailureKind.InvalidDocument)
            : verified;
    }

    private (VerificationResult Result, ISolanaReader? Reader) StartBatchVerification(string publisher, SolanaNetwork network)
    {
        var result = new VerificationResult { Network = network.ToString(), StandardVersion = BatchAnchor.Version };
        if (!PublicKey.IsValid(publisher))
        {
            return (Fail(result, "Identify Publisher", "A batched record can only be found through its publisher's wallet, and no valid wallet address was given.", VerificationFailureKind.ForeignSigner), null);
        }

        var reader = _readerFactory.Create(network);
        result.Signer = publisher;
        result.Steps.Add(new VerificationStep { Name = "Connect to Solana RPC", Passed = true, Detail = reader.RpcUrl });
        return (result, reader);
    }

    private async Task<VerificationResult> VerifyBatchedRecordAsync(
        ISolanaReader reader,
        VerificationResult result,
        string hash,
        SolanaNetwork network,
        List<string> bases,
        bool resolveChain,
        CancellationToken ct)
    {
        result.OnChainHash = hash;

        // Step 1: the record
        var (record, recordUrl, recordProblem) = await FetchCheckedAsync(bases, hash, content =>
            ComputeSha256Hex(content) == hash ? content : throw new FormatException("its content doesn't match the hash in its name."), ct);
        if (record is null)
        {
            return recordProblem is null
                ? Fail(result, "Download Off-Chain Document", "The record was not found at any of the publisher's storage locations.", VerificationFailureKind.FileDownloadFailed)
                : Fail(result, "Compare Hashes", $"No copy of the record matches its hash: {recordProblem}", VerificationFailureKind.HashMismatch);
        }
        result.FileUrl = recordUrl;
        result.ComputedHash = hash;
        result.OffChainDocumentJson = Encoding.UTF8.GetString(record);
        result.Steps.Add(new VerificationStep { Name = "Download Off-Chain Document", Passed = true, Detail = $"{record.Length:N0} bytes from {recordUrl}, hash matches" });

        // Steps 2 and 3: the proof, folded up to the root
        var (proof, proofUrl, proofProblem) = await FetchCheckedAsync(bases, BatchAnchor.ProofName(hash), content => BatchAnchor.ReadProof(content, hash), ct);
        if (proof is null)
        {
            return proofProblem is null
                ? Fail(result, "Check Batch Proof", "The record has no proof file: it was not anchored in a batch, or the proof was lost.", VerificationFailureKind.FileDownloadFailed)
                : Fail(result, "Check Batch Proof", $"No valid proof for the record: {proofProblem}", VerificationFailureKind.InvalidDocument);
        }
        result.Steps.Add(new VerificationStep
        {
            Name = "Check Batch Proof",
            Passed = true,
            Detail = $"d = {proof.DocumentId}, n = {proof.Number}: the path leads to batch root {proof.Root} ({proofUrl})"
        });
        result.Batch = new BatchReport
        {
            Root = proof.Root,
            LookupKey = BatchAnchor.DeriveLookupKey(result.Signer!),
            Record = new BatchLeaf(proof.DocumentId, proof.Number, proof.Hash, proof.PreviousHash),
            ProofUrl = proofUrl
        };

        // Steps 4 and 5: the transaction that anchored the root
        if (await FindBatchTransactionAsync(reader, result, EarliestAnchorTime(record), ct) is { } failure)
        {
            return failure;
        }

        // Step 6
        if (!ValidateEnvelope(record, result))
        {
            return result;
        }
        await ResolveLinksAsync(bases, result, ct);
        result.IsVerified = true;

        // Step 7. An append-only document has one version, so there is no history to look for
        if (resolveChain && !(EnvelopeValidator.IsAppendOnly(result.SchemaId) && proof.Number == 1))
        {
            await ResolveBatchedChainAsync(reader, result, proof, network, bases, ct);
        }
        return result;
    }

    /// <summary>Returns the failed result, or null when the batch was found.</summary>
    private async Task<VerificationResult?> FindBatchTransactionAsync(ISolanaReader reader, VerificationResult result, DateTimeOffset? notBefore, CancellationToken ct)
    {
        var batch = result.Batch!;
        BatchSearch search;
        try
        {
            search = await new BatchTransactionFinder(reader, _batchCache, _chainScan).FindAsync(result.Signer!, batch.Root, notBefore, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Batch lookup failed for root {Root}", batch.Root);
            return Fail(result, "Find Batch Transaction", $"RPC error: {ex.Message}", VerificationFailureKind.RpcError);
        }

        if (search.Matches.Count == 0)
        {
            return search is { ListComplete: true, Unread: 0 }
                ? Fail(result, "Find Batch Transaction",
                    $"Not anchored: no batch transaction of the publisher has root {batch.Root}. The batch may not have been sent yet.", VerificationFailureKind.NotAnchored)
                : Fail(result, "Find Batch Transaction",
                    $"Root {batch.Root} is not in the {search.Read.Count:N0} batches read so far, and not all of the publisher's batches were read. Try again to continue the search.",
                    VerificationFailureKind.Inconclusive);
        }

        var found = search.Matches[0];
        batch.PreviousRoot = found.PreviousRoot;
        result.TransactionId = found.Signature;
        result.Slot = found.Slot;
        result.BlockTime = ToTime(found.BlockTime);
        result.Signers = [result.Signer!];
        result.MemoProgram = MemoExtractor.PMemoProgramId;
        result.Steps.Add(new VerificationStep
        {
            Name = "Find Batch Transaction",
            Passed = true,
            Detail = $"{found.Signature}, {FormatDate(result.BlockTime)}, signed by the publisher, listed under the batch lookup key {batch.LookupKey}"
        });

        // Replays and forks (section 3.3) among the batches that were read
        var replays = search.Matches.Skip(1).Select(b => b.Signature).ToList();
        if (replays.Count > 0)
        {
            result.Warnings.Add($"Replay: the publisher anchored this batch root more than once ({string.Join(", ", replays)}). The earliest transaction counts.");
        }
        var forks = search.Read.Where(b => b.PreviousRoot == found.PreviousRoot && b.Root != found.Root).Select(b => b.Signature).ToList();
        if (forks.Count > 0)
        {
            result.Warnings.Add($"Fork: other batches of the publisher follow the same previous batch ({string.Join(", ", forks)}).");
        }
        return null;
    }

    /// <summary>
    /// Section 8, step 7: a batched record has no lookup key on-chain, so later versions are only found when they were
    /// anchored individually or the key index lists them. The report never claims the history is complete.
    /// </summary>
    private async Task ResolveBatchedChainAsync(ISolanaReader reader, VerificationResult result, BatchProof proof, SolanaNetwork network, List<string> bases, CancellationToken ct)
    {
        var publisher = result.Signer!;
        var versions = new List<ChainVersion> { ToChainVersion(result) };

        try
        {
            versions.AddRange(await new VersionChainResolver(reader, _chainScan.MaxPages).ListByLookupKeyAsync(publisher, proof.DocumentId, ct));

            if (proof.PreviousHash is { } previousHash && versions.All(v => v.Hash != previousHash))
            {
                await AddBatchedVersionAsync(previousHash);
            }

            var indexed = await ReadKeyIndexAsync(bases, publisher, proof.DocumentId, ct);
            if (indexed is { Count: > 0 } && indexed[^1] is { } latest && latest.Number > versions.Max(v => v.Number)
                && !await AddBatchedVersionAsync(latest.Hash))
            {
                result.Warnings.Add($"The key index lists a newer version {latest.Number} ({latest.Hash}), which could not be verified.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Version lookup failed for batched record {Hash}", proof.Hash);
            result.Warnings.Add($"The version history could not be fully checked: {ex.Message}");
        }

        var chain = new VersionChainReport
        {
            LookupKey = DocumentLookupKey.Derive(publisher, proof.DocumentId),
            ScanComplete = false,
            Versions = versions.OrderBy(v => v.Number).ThenBy(v => v.Slot).ToList(),
            Previous = versions.FirstOrDefault(v => v.Number == proof.Number - 1 && v.Hash == proof.PreviousHash),
            Latest = versions.Where(v => v.Number > proof.Number).OrderByDescending(v => v.Number).ThenByDescending(v => v.Slot).FirstOrDefault()
        };
        if (proof.Number > 1 && chain.Previous is null)
        {
            chain.Warnings.Add($"Chain gap: previous version {proof.Number - 1} (h = {proof.PreviousHash}) was not found.");
        }
        if (chain.Latest is { } newest && await FindVerifiedCopyAsync(bases, newest.Hash, newest.LocationHint, ct) is { } copy)
        {
            var status = EnvelopeValidator.ReadStatus(copy.Content);
            chain.LatestIsVoided = status?.IsVoided;
            chain.LatestVoidReason = status?.Reason;
        }

        result.Chain = chain;
        result.Warnings.AddRange(chain.Warnings);
        result.Steps.Add(new VerificationStep
        {
            Name = "Check Version Chain",
            Passed = true,
            IsWarning = true,
            Detail = chain.Latest is { } superseding
                ? $"superseded by version {superseding.Number} ({FormatDate(superseding.BlockTime)})"
                : "Superseded status unknown: no newer version was found, but the chain doesn't list the versions of a batched document."
        });

        async Task<bool> AddBatchedVersionAsync(string hash)
        {
            var (other, _) = StartBatchVerification(publisher, network);
            other = await VerifyBatchedRecordAsync(reader, other, hash, network, bases, resolveChain: false, ct);
            if (!other.IsVerified || other.Batch!.Record!.DocumentId != proof.DocumentId) return false;

            versions.Add(ToChainVersion(other));
            return true;
        }
    }

    private static ChainVersion ToChainVersion(VerificationResult batched)
    {
        var record = batched.Batch!.Record!;
        return new ChainVersion
        {
            Signature = batched.TransactionId!,
            DocumentId = record.DocumentId!,
            Number = record.Number,
            Hash = record.Hash!,
            PreviousHash = record.PreviousHash,
            Slot = batched.Slot ?? 0,
            BlockTime = batched.BlockTime
        };
    }

    /// <summary>A v4 transaction: checks its shape and, when the publisher wrote a manifest, what it anchored.</summary>
    private async Task<VerificationResult> VerifyBatchTransactionAsync(ISolanaReader reader, OnChainMemo memo, ChainTransaction tx, VerificationResult result, CancellationToken ct)
    {
        var errors = BatchAnchor.ValidateMemo(memo);
        errors.AddRange(BatchAnchor.ValidateTransaction(tx, result.Signer!));
        if (errors.Count > 0)
        {
            return Fail(result, "Validate v4 Batch", string.Join(" ", errors), VerificationFailureKind.InvalidMemo);
        }

        var batch = result.Batch = new BatchReport
        {
            Root = memo.Root!,
            PreviousRoot = memo.PreviousHash,
            LookupKey = BatchAnchor.DeriveLookupKey(result.Signer!)
        };
        result.Steps.Add(new VerificationStep
        {
            Name = "Validate v4 Batch",
            Passed = true,
            Detail = $"root {batch.Root}, {(batch.PreviousRoot is null ? "the publisher's first batch" : $"after {batch.PreviousRoot}")}"
        });
        result.IsVerified = true;

        var bases = await ResolveLocationsAsync(reader, result, ct);
        var (leaves, url, problem) = await FetchCheckedAsync(bases, BatchAnchor.ManifestName(batch.Root), content => BatchAnchor.ReadManifest(content, batch.Root), ct);
        if (leaves is not null)
        {
            batch.Leaves = leaves;
            batch.ManifestUrl = url;
        }
        if (problem is not null)
        {
            result.Warnings.Add($"The batch manifest was ignored: {problem}");
        }
        result.Steps.Add(new VerificationStep
        {
            Name = "Check Batch Manifest",
            Passed = problem is null,
            IsWarning = problem is not null,
            Detail = problem
                ?? (leaves is null
                    ? "The publisher published no list of this batch's records. Each record can be verified from its own hash."
                    : $"{leaves.Count(l => !l.IsPadding):N0} records and {leaves.Count(l => l.IsPadding):N0} padding leaves rebuild to the root ({url})")
        });
        return result;
    }

    /// <summary>The document's versions, oldest first, or null when no base has an index. Throws when the index can't be read or used.</summary>
    private async Task<IReadOnlyList<BatchIndexVersion>?> ReadKeyIndexAsync(List<string> bases, string publisher, string documentId, CancellationToken ct)
    {
        var (versions, _, problem) = await FetchCheckedAsync(
            bases, BatchAnchor.IndexName(publisher, documentId), content => BatchAnchor.ReadIndex(content, documentId), ct, reportUnavailable: true);
        return versions is null && problem is not null
            ? throw new InvalidOperationException($"The key index could not be read: {problem}")
            : versions;
    }

    /// <summary>
    /// Fetches <c>{base}/{name}.json</c> and returns the first copy that passes <paramref name="read"/>.
    /// Problem says why a copy that exists was refused; it is null when a copy passed or there is none.
    /// </summary>
    /// <param name="reportUnavailable">Also reports bases that couldn't be reached, as opposed to not having the file.</param>
    private async Task<(T? Value, string? Url, string? Problem)> FetchCheckedAsync<T>(
        List<string> bases, string name, Func<byte[], T> read, CancellationToken ct, bool reportUnavailable = false) where T : class
    {
        string? problem = null;
        foreach (var url in bases.Select(b => LocationAccount.BuildUrl(b, name)).OfType<string>().Distinct())
        {
            var fetched = await _fetcher.FetchAsync(url, ct);
            if (!fetched.Success)
            {
                if (reportUnavailable && fetched.Error?.StartsWith("HTTP 404", StringComparison.Ordinal) != true) problem ??= fetched.Error;
                continue;
            }

            try
            {
                return (read(fetched.Content!), url, null);
            }
            catch (FormatException ex)
            {
                problem = $"{url}: {ex.Message}";
            }
        }
        return (null, null, problem);
    }

    /// <summary>
    /// A moment the record can't have been anchored before, or null when its type has none. It only narrows the search for
    /// the transaction: a wrong value makes a record harder to find, it can't make a false one verify.
    /// </summary>
    private static DateTimeOffset? EarliestAnchorTime(byte[] record)
    {
        try
        {
            return QueryReceiptRecord.ReadExecutedAt(record) is { } executedAt && executedAt > DateTimeOffset.UnixEpoch
                ? executedAt - ClockTolerance
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
