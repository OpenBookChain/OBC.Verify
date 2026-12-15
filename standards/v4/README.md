# OBC Verifiable Record Standard v4: Batch Anchors

**Status:** Draft  
**Introduced:** 2026  
**Builds on:** [v3](../v3/README.md)  
**Schemas:** [`onchain-schema.json`](onchain-schema.json) | [`proof-schema.json`](proof-schema.json) | [`index-schema.json`](index-schema.json) | [`batch-schema.json`](batch-schema.json)

## 1. Overview

v3 anchors each record with its own transaction. v4 anchors **many v3 records with one transaction**: the publisher builds a Merkle tree over the records and puts only the root on-chain.

- **Records are unchanged.** A batched record is an ordinary v3 record: the same envelope, the same `{base}/{h}.json` file, the same `d`/`n`/`p` rules. Only *how it is anchored* changes, so a record's bytes and hash don't depend on how it was anchored.
- **The memo reveals almost nothing.** It carries the root and a link to the previous batch. Neither the number of records nor their `d`, `n` or `h` appear on-chain.
- **Each record carries its own proof** in `{base}/{h}.proof.json`. A verifier checks one record without seeing any other record of the batch.
- **A record can be found from its document id.** A key index file, named after the v3 lookup key `k`, lists the record's versions (section 6). A verifier who can compute `d` finds the record without the publisher's help.
- **A batch can be listed from the chain** when the publisher opts in: a batch manifest `{base}/{r}.batch.json` lists the batch's leaves (section 7).
- **Batches form a chain.** Each batch links to the root of the previous batch of the same publisher, so a missing or forked batch shows up.

Every file is written **before** the batch transaction is sent: nothing in them depends on the transaction. When to batch and what it costs is in sections 9 and 11.

## 2. Terms

| Term | Meaning |
|---|---|
| Batch | One v4 transaction and the set of records whose leaves make up its tree |
| Leaf | The hash committing to one record's `d`, `n`, `h` and `p` (section 4.1) |
| Root (`r`) | RFC 6962 Merkle tree hash over a batch's leaves |
| Audit path | The sibling hashes from a leaf up to the root (section 4.3) |
| Proof file | `{h}.proof.json`, the audit path of one record (section 5) |
| Key index | `{k}.index.json`, the versions of one document, found from `d` (section 6) |
| Batch manifest | `{r}.batch.json`, the leaves of one batch, found from the chain (section 7) |
| Batch lookup key (`bk`) | Per-publisher address listed in every batch transaction (section 3.2) |
| Batch chain | The batches of one publisher, linked by `p` (section 3.3) |

Everything else (P, L, base, `d`, `n`, `p`, `h`, `k`) is as in v3. In file names, `k` is written as **lowercase hex of its 32 bytes**, not base58, so names don't depend on case.

## 3. On-chain batch memo

Memo instruction signed by P, with the **p-memo** program (`Memo4c2pN8afCj432Lb7RMVKi9PbQnnW7ewFFaV3oAH`), as in v3. See [`onchain-schema.json`](onchain-schema.json).

```json
{"v":"4","r":"a01996cd03d25bcb99ab95a9715f282c9158b224688c4dd5436be22a44cbed31","p":"93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b"}
```

| Key | Required | Description |
|---|---|---|
| `v` | yes | `"4"` |
| `r` | yes | Root of this batch, lowercase hex SHA-256 |
| `p` | except the first batch | `r` of the publisher's previous batch. Absent only on the publisher's first batch |

- No other keys. v4 memos carry **no tenant fields**: they would describe the batch, not a record.
- About 150 bytes, far below the 950-byte v3 limit.
- `p` here links *batches*. It is unrelated to a record's `p`, which lives in the leaf.

### 3.1 Transaction

A batch transaction holds exactly one v4 memo instruction signed by P and one 0-lamport `System.Transfer` from P to `bk`. Like the v3 lookup key, `bk` creates no account and adds no fee.

It may also hold ComputeBudget instructions (compute limit, priority fee), which publishers need under congestion. Verifiers ignore them. Any other instruction, or a second v4 memo, makes the transaction invalid as a batch.

### 3.2 Batch lookup key

```
bk = sha256( utf8("obc-batch") ‖ P (32 bytes) )   → 32 bytes, used as a Solana address
```

`getSignaturesForAddress(bk)` lists every batch of P, without scanning P's whole history. This is how a verifier finds the transaction that anchored a root. Test vector: P = `DPVzN6gC9uQVmD1JEXmnEfG3rStwFGpotVhAoSVAtLM5` gives bk = `9ng5A32mJMBEegwpvZHfZV3cod9qwx36Vt21hqrg1ceY`.

### 3.3 Batch chain

- A publisher's batches are anchored one at a time. Each batch's `p` is the `r` of the previous **finalized** batch.
- An **empty batch**, one with no records, is allowed: it holds exactly one padding leaf (section 4.2). A publisher that anchors on a fixed schedule, empty or not, makes the timing of its activity invisible on-chain.
- **Every root is unique within a publisher.** A batch never has zero leaves, and no two batches share a leaf: a record version is anchored once, and padding leaves are random. Without that, two empty batches would have the same root and `p` would no longer name one batch.
- Two finalized batches of the same P with the same `p` (or two first batches) are a **fork**. Two finalized batches of the same P with the same `r` are a **replay**. Verifiers report both and never pick one silently.

## 4. Tree

### 4.1 Leaf

```
leaf(e) = SHA-256( 0x00 ‖ utf8(e.d) ‖ 0x0A ‖ utf8(decimal e.n) ‖ 0x0A ‖ utf8(e.h) ‖ 0x0A ‖ utf8(e.p) )
```

- `e.h` and `e.p` are lowercase hex. `e.p` is the empty string when `e.n` = 1.
- The leaf commits to `d`, `n` and `p` as well as `h`, so everything a v3 memo signs about a record is signed by the root.
- The `0x00` prefix and the trailing `p` field keep leaves distinct from interior nodes and from acc-period-close member leaves.

### 4.2 Root

RFC 6962 Merkle tree hash over the leaves in the publisher's order, the same tree as [acc-period-close](../v3/types/acc-period-close/1/README.md#32-merkle-root):

```
node(l,r) = SHA-256( 0x01 ‖ l ‖ r )
MTH(list) = list[0] for one leaf; otherwise node(MTH(first k), MTH(rest)),
            k = the largest power of two smaller than the count
r         = MTH(leaves)      (a batch has at least one leaf)
```

- The order is up to the publisher. It has no meaning, and verifiers must not rely on it.
- A publisher may add **padding leaves**, 32 random bytes each, to hide a batch's size from record holders, e.g. up to the next power of two. A padding leaf has no record and no proof file. An empty batch holds exactly one padding leaf (section 3.3).

### 4.3 Audit path

The audit path of a leaf lists, from the leaf upwards, each sibling and the side it is on. A verifier folds it:

```
node = leaf
for each step (side, sibling):
    node = side == "l" ? SHA-256(0x01 ‖ sibling ‖ node)
                       : SHA-256(0x01 ‖ node ‖ sibling)
assert node == r
```

The path length shows the depth of the tree, not its exact size. With padding to a power of two, all records of a batch have the same path length.

## 5. Proof file

Stored next to the record as `{base}/{h}.proof.json` for every base in L. See [`proof-schema.json`](proof-schema.json).

```json
{
  "version": 4,
  "h": "f998fe06afa0cfbe73e0449dc2b1698309e1b5714960f027b2858312b152c275",
  "d": "doc-2",
  "n": 1,
  "r": "a01996cd03d25bcb99ab95a9715f282c9158b224688c4dd5436be22a44cbed31",
  "path": [
    { "s": "r", "h": "7065ee1db5fb84b2109494e3989db13872e37a692dc64c3f9d1e0c903523e037" },
    { "s": "l", "h": "93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b" },
    { "s": "r", "h": "1d8c435804c0ebded73d4e0e6d2133cbbd4d27ee15e2e58db7f75f357e8e3a18" }
  ]
}
```

| Field | Required | Description |
|---|---|---|
| `version` | yes | `4` |
| `h` | yes | The record's hash. Must equal the `{h}` in the file name |
| `d`, `n` | yes | The record's document id and version number |
| `p` | when `n` > 1 | The previous version's hash |
| `r` | yes | The batch root |
| `path` | yes | Audit path, leaf upwards. `s` is the side of the sibling (`l` or `r`). Empty for a batch of one leaf |

- **The proof file holds nothing that depends on the transaction**, so it is written with the record, before the batch is sent. The transaction is found from `r` through `bk` (section 8, step 4).
- **The proof file is not trusted.** `h` can't cover it. Everything in it is checked against the chain: a wrong or hostile proof file can make verification fail, never succeed falsely.
- A proof file is final once its batch is finalized. Before that, a publisher that rebuilds the batch (section 9) overwrites it.

## 6. Key index

Lets anyone who can compute a record's `d` find it, without the chain listing `d` and without the publisher's help. Stored as `{base}/{k}.index.json` for every base in L, where `k` is the v3 [document lookup key](../v3/README.md#33-document-lookup-key) of `d` under P, in lowercase hex. See [`index-schema.json`](index-schema.json).

```json
{
  "version": 4,
  "d": "240601d28cb8672192f5ffc0dc2cddae9a89a3976a1372535647dfb7020aa61f",
  "versions": [
    { "n": 1, "h": "f998fe06afa0cfbe73e0449dc2b1698309e1b5714960f027b2858312b152c275" }
  ]
}
```

| Field | Required | Description |
|---|---|---|
| `version` | yes | `4` |
| `d` | yes | The document id. Must give the `k` of the file name |
| `versions` | yes | Every version published so far, in order of `n`: `n` and `h` |

- Publishers write it for **every batched record**, and update it when a later version is published. They may write it for v3-anchored records too; a verifier finds those through `k` on-chain anyway.
- **It is a pointer, not evidence.** Every `h` it names is then verified like any record (section 8). A missing or wrong index makes a record hard to find; it can't make a false record verify.
- It reveals nothing beyond what the records already show: the name is a hash of `d` and P, and whoever can compute `d` can find the records anyway.
- Who can compute `d` depends on the type. A private-mode `d` (v3 section 3.2) needs the tenant's key K, so the index helps only the tenant and auditors given K. A type may define a `d` that anyone holding its business key can compute: `obc.query-receipt/1` derives `d` from the `queryId` alone.

Test vectors (P as in section 3.2): `d` = `240601d28cb8672192f5ffc0dc2cddae9a89a3976a1372535647dfb7020aa61f` gives the file name `9ba5afb406efe8de6795e2f7b556c7bae771c32a45ad02b8b6ad0ffb7d9334bd.index.json`; `d` = `1d4a4e102d0b0cac6a19a9e909d7443a28f3ebffae42b501de141b6e5b671122` gives `68ca387a4c6d3c122343c97b99c24e4694177b206e264f2b55b89187f447f4a5.index.json`.

## 7. Batch manifest (optional)

Lets a verifier who starts from the chain see what a batch anchored. Stored as `{base}/{r}.batch.json` for every base in L. See [`batch-schema.json`](batch-schema.json).

```json
{
  "version": 4,
  "r": "93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b",
  "leaves": [
    { "d": "doc-0", "n": 2, "h": "db87cee52504ca5732bad49ddb1d5b8551c011c1891996d58aacae47f66585ed", "p": "169b5b823c62b64ca7e5f8456a13c8d5d06f4ece522a58bc2b8a784dcf3609b0" },
    { "d": "doc-1", "n": 1, "h": "33112ee14ee469c3eb52fe90322ec81dd404a0093d565a6d71ce77cbc8124e3b" }
  ]
}
```

This is the 2-entry batch of the test vectors (section 12).

| Field | Required | Description |
|---|---|---|
| `version` | yes | `4` |
| `r` | yes | The batch root. Must equal the `{r}` in the file name |
| `leaves` | yes | Every leaf in tree order: `{d, n, h, p}` for a record (`p` when `n` > 1), or `{pad}` with the leaf hash for a padding leaf |

- A verifier recomputes every leaf, rebuilds the tree, and checks it gives `r`. It can then fetch each record as `{h}.json`, and could rebuild any lost proof file.
- **Optional, per tenant.** It shows everyone who can read the base how big each batch is and which records were anchored together, which per-record proofs alone don't. Padding doesn't hide the size from it: padding leaves are marked. A tenant who wants batch size and grouping hidden publishes no manifest; its records are then verified from the document side only (section 8).
- The OBC platform writes it for every batch, so an auditor with access to the storage can open all of a batch's evidence from its transaction. Who may read it is decided by the storage: on a public base, that is everyone.
- Like the proof file, it is written before the batch is sent and is not trusted: a manifest that doesn't rebuild to `r` is reported and ignored.

## 8. Verification protocol

A verifier starts from one of:
- **a record**: its file `{h}.json`, or its `h`, and its publisher P;
- **a document id**: a `d` it can compute (e.g. from a `queryId`) and P. Look up P's location account (v3), fetch `{base}/{k}.index.json` (section 6), check that its `d` gives `k`, and continue below with each `h` it lists, latest first;
- **the chain**: a batch transaction of P, found through `bk`. Fetch `{base}/{r}.batch.json` (section 7) if the publisher wrote one, rebuild the tree, and continue below with each record.

For a record:

1. **Fetch the record** `{base}/{h}.json` through P's location account, exactly as v3 steps 4–7, and check its hash.
2. **Fetch the proof** `{base}/{h}.proof.json` from the same bases. Check that `version` is 4, that its `h` equals the record's, and that `p` is present exactly when `n` > 1.
3. **Recompute the leaf** from the proof's `d`, `n`, `h`, `p` (section 4.1) and **fold the path** (section 4.3). The result must equal the proof's `r`.
4. **Find the transaction:** list `bk` (section 3.2) and take the finalized transaction whose v4 memo has that `r`. None means the record is **not anchored** (yet). More than one is a **replay** (section 3.3): report it, and use the earliest for the anchor time.
5. **Check the memo:** a p-memo instruction signed by P with `v == "4"` and `r` equal to the proof's `r`. Report P as in v3 step 3, and the block time as the anchor time.
6. **Validate** the envelope and `data` as in v3 steps 8–9 (a tombstone skips the data check).
7. **Version chain**, using the record's `d`, `n` and `p` from the proof:
   - **Backwards:** if `n` > 1, look for the previous version with `h == p`. It may be a v3 record (found through `k`, v3 step 11) or a batched one (`{p}.proof.json`). If neither is found, report **chain gap**.
   - **Forwards:** a batched record has no lookup-key transfer, so later versions can't be found from the chain alone. The key index lists them if the publisher keeps it up to date, but it is not evidence that no later version exists. Report **superseded status unknown** unless a later version is known (a v3 record under `k`, a version in the key index, an acc-period-close listing the document).
8. **Batch chain (optional):** check that the batch's `p` leads back through finalized batches of P without gaps or forks.

The record is **authentic** when steps 1–5 pass, independently of steps 7 and 8, as in v3.

## 9. Publisher rules

- **Order of work** for a batch:
  1. Build the records, the tree, `r`, and a proof per record.
  2. Upload every `{h}.json` and `{h}.proof.json`, update each `{k}.index.json`, and upload `{r}.batch.json` if the tenant publishes manifests.
  3. Send the batch transaction.

  A record counts as **published** only once its batch transaction is finalized. Until then, publishers show it as pending anchor.
- **If the transaction seems to fail** (an error, a timeout, a dropped confirmation), it may still land until its blockhash expires. Resend the same `r` (the same signed transaction, or a new one with the same memo) as often as needed.
- **Rebuild with a new `r` only once the earlier transaction can no longer land:** its `lastValidBlockHeight` has passed and `getSignatureStatuses` reports nothing for every signature sent. Rebuilding earlier risks two finalized batches with the same `p`, a fork, and overwritten proofs for the batch that did land. After a rebuild, overwrite the proofs and the manifest. Files that point at a root that never finalized are harmless: they fail step 4.
- **What may be batched:** any v3 record, including tombstones, under these rules:
  - At most one version of a `d` per batch.
  - Version `n` + 1 is published only after the batch or transaction holding version `n` is finalized, as in v3 section 3.4.
  - A document may mix modes: some versions anchored by v3 transactions, others in batches. `n` and `p` continue across them.
- **Append-only types** (`appendOnly: true` in [`types.json`](../v3/types.json)) only ever have `n` = 1 and are the intended use. Batching them loses nothing.
- **Versioned types** lose one guarantee when batched: with no lookup key on-chain, nobody can show from the chain alone that no newer version exists (step 7). Publishers must only batch versioned types when the tenant has chosen to, and should keep acc-period-close records, which list each document's latest version, anchored individually.

## 10. Security and privacy considerations

- **What is public on-chain:** that P anchored a batch at a time, and the chain of batches. Not the number of records, their documents, versions or types.
- **What record holders learn:** the record's own `d`, `n`, `p` and the depth of the tree. Siblings in the path are hashes and reveal nothing about other records. Padding hides the exact size.
- **What the base reveals:** the records, proofs and key indexes, as in v3 (where every `h` is on-chain). With manifests, also each batch's size and grouping.
- **Same integrity as v3:** changing a record changes `h`, so the leaf and the root no longer match a finalized memo signed by P.
- **Weaker discovery than v3:** see section 9. The batch chain shows that *some* batches exist; the key index and manifest help find records but are not evidence.
- **Proof files must be kept.** Losing a proof file makes a batched record unverifiable even though its anchor exists, so it needs the same retention as `{h}.json`. A verifier that has the record, the full leaf list of the batch (e.g. a manifest) and the transaction can rebuild a lost proof.
- **Key compromise** of P has the same effect as in v3.

## 11. Costs

- One transaction (5000 lamports) per batch, whatever its size.
- A batch memo is about 150 bytes; compute is about the same as one v3 record transaction.
- Off-chain per record: a proof file of about 120 bytes plus 80 bytes per tree level, and a key index of about 150 bytes. Per batch, an optional manifest of about 200 bytes per leaf.
- A verifier that starts from a record lists `bk` once per publisher to find transactions, and can cache it.

## 12. Test vectors

Entries `i = 0 … count-1`: `d = doc-{i}`, `h = hex(SHA-256("h{i}"))`. Every third entry (`i` divisible by 3) is version 2 with `p = hex(SHA-256("p{i}"))`; the others are version 1 with no `p`.

Leaves:

| i | n | leaf |
|---|---|---|
| 0 | 2 | `d3165049eab7726424618c2448289fe766214071b862906aab19ee7a7ba4575d` |
| 1 | 1 | `78aed835da477f4a99159be457ea149488466d41a8e140516d7d9f3e61d7f51c` |
| 2 | 1 | `8689061af4ad1de5370ce654fa6c38f121d0cc88f9bd26e3dc4f994d27904cbb` |

Roots:

| Entries | Root |
|---|---|
| 1 | `d3165049eab7726424618c2448289fe766214071b862906aab19ee7a7ba4575d` |
| 2 | `93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b` |
| 3 | `6b83c5110115da3815f6f920deb23a4ac78b3ae7e31592460c09aedf0e0bbe01` |
| 5 | `a01996cd03d25bcb99ab95a9715f282c9158b224688c4dd5436be22a44cbed31` |
| 8 | `dbd3cb4289153ebc926983440b96ff5244b0919b328f7f967514b41907d3ca52` |

The proof in section 5 is the path of entry 2 in the 5-entry batch. The key index vectors are in section 6.
