using System.Collections.Concurrent;
using OBC.Verify.Web.Services.Solana;

namespace OBC.Verify.Web.Services.Standard;

/// <summary>
/// What batch lookups already read. A transaction never changes once it has settled, and the RPC is rate limited, so
/// each is read once per server. Null values are transactions that list a lookup key but aren't valid batches.
/// </summary>
public sealed class BatchTransactionCache
{
    private const int MaxEntries = 50_000;
    private readonly ConcurrentDictionary<(string Publisher, string Signature), BatchTransaction?> _entries = new();

    public bool TryGet(string publisher, string signature, out BatchTransaction? batch)
        => _entries.TryGetValue((publisher, signature), out batch);

    public void Add(string publisher, string signature, BatchTransaction? batch)
    {
        if (_entries.Count >= MaxEntries) _entries.Clear();
        _entries[(publisher, signature)] = batch;
    }

    private readonly ConcurrentDictionary<(string RpcUrl, string LookupKey), BatchListing> _listings = new();

    /// <summary>What is known of a lookup key's history, or an empty listing.</summary>
    public BatchListing GetListing(string rpcUrl, string lookupKey)
        => _listings.GetValueOrDefault((rpcUrl, lookupKey), BatchListing.Empty);

    public void SetListing(string rpcUrl, string lookupKey, BatchListing listing)
    {
        if (listing.Entries.Count > MaxEntries) return;
        if (_listings.Values.Sum(l => l.Entries.Count) > MaxEntries * 4) _listings.Clear();
        _listings[(rpcUrl, lookupKey)] = listing;
    }
}

/// <param name="Entries">A gapless stretch of the history, newest first.</param>
/// <param name="ReachesStart">Nothing is older than the last entry.</param>
public sealed record BatchListing(IReadOnlyList<ChainSignature> Entries, bool ReachesStart)
{
    public static BatchListing Empty { get; } = new([], false);
}

/// <param name="Matches">Batches with the wanted root, oldest first. More than one is a replay.</param>
/// <param name="Read">Every valid batch that was read.</param>
/// <param name="Unread">Transactions listed but not read, because the root was found or the limit was reached.</param>
/// <param name="ListComplete">False when the publisher has more batches than were listed.</param>
public sealed record BatchSearch(
    IReadOnlyList<BatchTransaction> Matches,
    IReadOnlyList<BatchTransaction> Read,
    int Unread,
    bool ListComplete);

/// <summary>Finds the transaction that anchored a batch root, through the batch lookup key bk (v4 section 8, step 4).</summary>
public sealed class BatchTransactionFinder(ISolanaReader reader, BatchTransactionCache cache, ChainScanOptions options, TimeProvider? timeProvider = null)
{
    /// <summary>Younger transactions aren't cached: at "confirmed" commitment they could still be rolled back.</summary>
    private static readonly TimeSpan SettledAfter = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <param name="notBefore">
    /// The record can't be anchored before this, when it says so itself. Batches are then read from that moment on and
    /// the search stops at the first match, which is the earliest one. Without it they are read newest first, and the
    /// search goes on after a match to report replays and forks, up to the limit.
    /// </param>
    public async Task<BatchSearch> FindAsync(string publisher, string root, DateTimeOffset? notBefore, CancellationToken ct = default)
    {
        var (listed, listComplete) = await ListAsync(BatchAnchor.DeriveLookupKey(publisher), notBefore, ct);

        IEnumerable<ChainSignature> candidates = listed.Where(e => !e.Failed && !IsBefore(e, notBefore));
        if (notBefore is not null) candidates = candidates.Reverse();
        var queue = candidates.ToList();

        var matches = new List<BatchTransaction>();
        var read = new List<BatchTransaction>();
        var reads = 0;
        var unread = 0;
        foreach (var entry in queue)
        {
            var done = notBefore is not null && matches.Count > 0;
            if (!cache.TryGet(publisher, entry.Signature, out var batch))
            {
                if (done || reads >= options.MaxBatchReads)
                {
                    unread++;
                    continue;
                }

                reads++;
                var tx = await reader.GetTransactionAsync(entry.Signature, ct);
                if (tx is null)
                {
                    // Listed but not served: unknown, not "no batch"
                    unread++;
                    continue;
                }
                batch = BatchAnchor.ReadTransaction(tx, publisher);
                if (tx.BlockTime is { } time && _timeProvider.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(time) > SettledAfter)
                {
                    cache.Add(publisher, entry.Signature, batch);
                }
            }

            if (batch is null) continue;
            read.Add(batch);
            if (batch.Root == root) matches.Add(batch);
        }

        return new BatchSearch(matches.OrderBy(b => b.Slot).ToList(), read, unread, listComplete);
    }

    /// <summary>
    /// The history of the lookup key back to <paramref name="notBefore"/>, or to its start. Listing goes on from what an
    /// earlier lookup reached, also one that was cut short: anyone can send transactions to a lookup key, so there may
    /// be more than one lookup can list.
    /// </summary>
    private async Task<(IReadOnlyList<ChainSignature> Entries, bool Complete)> ListAsync(string lookupKey, DateTimeOffset? notBefore, CancellationToken ct)
    {
        var known = cache.GetListing(reader.RpcUrl, lookupKey);
        var entries = new List<ChainSignature>();
        var joined = known.Entries.Count == 0;
        var reachesStart = false;
        var pages = Math.Max(1, notBefore is null ? options.MaxPages : options.MaxBatchListPages);
        if (!joined) pages++; // the page that only catches up with what is known doesn't count, or a low limit would never get further
        try
        {
            for (var page = 0; page < pages && !reachesStart && !(joined && entries.Count > 0 && IsBefore(entries[^1], notBefore)); page++)
            {
                var next = await reader.GetSignaturesAsync(lookupKey, entries.Count > 0 ? entries[^1].Signature : null, VersionChainResolver.PageSize, ct);
                var overlap = joined ? -1 : next.ToList().FindIndex(e => e.Signature == known.Entries[0].Signature);
                if (overlap >= 0)
                {
                    entries.AddRange(next.Take(overlap));
                    entries.AddRange(known.Entries);
                    reachesStart = known.ReachesStart;
                    joined = true;
                    continue;
                }

                entries.AddRange(next);
                if (next.Count < VersionChainResolver.PageSize)
                {
                    reachesStart = joined = true;
                }
            }
        }
        finally
        {
            // Entries that could still be rolled back aren't kept, and neither is a stretch with a gap before what is known
            if (joined)
            {
                var settled = entries.SkipWhile(e => e.BlockTime is not { } time
                    || _timeProvider.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(time) <= SettledAfter).ToList();
                cache.SetListing(reader.RpcUrl, lookupKey, new BatchListing(settled, reachesStart && settled.Count > 0));
            }
        }

        return (entries, reachesStart || (joined && entries.Count > 0 && IsBefore(entries[^1], notBefore)));
    }

    private static bool IsBefore(ChainSignature entry, DateTimeOffset? notBefore)
        => notBefore is { } limit && entry.BlockTime is { } time && DateTimeOffset.FromUnixTimeSeconds(time) < limit;
}
