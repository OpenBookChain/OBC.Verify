# Query Receipt Records (`obc.query-receipt/1`)

**Status:** Draft  
**Type:** `query-receipt`  
**Schema:** [`schema.json`](schema.json)

## 1. Overview

A query receipt records one SQL query that OBC FinAI ran on an organization's data: the SQL, the result it returned, who ran it and when. Reports written by people or AI agents cite a receipt by its `queryId`.

A `query-receipt` record anchors such a receipt so its content can't be changed later without detection:

- The receipt's `queryId` already commits to its full content: it is a random nonce followed by a hash of every receipt field (section 3).
- The record's `data` always holds the `queryId` and a few fields that identify the receipt.
- **The content is optional.** When the tenant chooses to publish it, `data.content` holds the rest of the receipt in plain text: the SQL, the result, the summary, the user and the tool. Anyone holding the record can then recompute the `queryId` without FinAI. Without it, the record anchors the `queryId` only, and the content has to come from FinAI or another copy.
- **An auditor can find the record from the `queryId` alone.** The document id `d` is derived from the `queryId` (section 2), and the v4 key index maps `d` to the record (section 4).

Receipts never change, so a receipt record is always version `n = 1` and the type is **append-only**. It is meant to be anchored in [v4 batches](../../../../v4/README.md), but a v3 record transaction works too.

## 2. Record

| Envelope field | Value |
|---|---|
| `type` | `query-receipt` |
| `schema` | `obc.query-receipt/1` |
| `links` | None |
| `status` | `active`. Receipts have no later versions, so no tombstones either |

**Document id:** this type defines its own `d` instead of the modes of [v3 section 3.2](../../../README.md#32-document-id):

```
d = lowercase hex( SHA-256( utf8("obc-query-receipt\n" ‖ queryId) ) )
```

- Anyone with the `queryId` can compute it. That is the point: an auditor goes from the `queryId` in a report to the record without FinAI or the tenant's key K.
- No HMAC is needed. The v3 private mode hides predictable source keys, such as journal numbers, from guessing. A `queryId` starts with a 128-bit random nonce, so nobody can guess one, and a `d` reveals nothing to whoever lacks the `queryId`.
- The `queryId` hashes the origin organization, so it is unique on its own. A receipt copied into another FinAI organization keeps its `queryId` and maps to the same `d`.
- **Publishers skip a receipt whose `d` already has a version under the same P**, finalized or pending. That keeps copies served by one publisher to a single `n = 1` record. Copies under different publishers are anchored separately, once per publisher, under different `k`.

Test vectors: the `queryId`s of section 3 give `d` = `240601d28cb8672192f5ffc0dc2cddae9a89a3976a1372535647dfb7020aa61f` (vector 1) and `1d4a4e102d0b0cac6a19a9e909d7443a28f3ebffae42b501de141b6e5b671122` (vector 2). Their key index file names are in [v4 section 6](../../../../v4/README.md#6-key-index).

**Booking date:** none. Receipts are never members of an accounting period close.

### 2.1 `data`

| Field | Required | Description |
|---|---|---|
| `queryId` | yes | The receipt's 64-character `queryId` (section 3) |
| `algorithm` | yes | `obc-finai-receipt-v1`, the algorithm the `queryId` hash follows |
| `originOrganizationId` | no | The FinAI organization whose data the query ran on. Absent on receipts made before origins were recorded; it is then the empty string in the hash |
| `executedAt` | yes | When the query ran, ISO 8601 UTC with milliseconds (e.g. `2025-12-02T00:00:00.123Z`). Also part of the hash |
| `dataReference` | no | Which data the query ran against (a sync high-water mark, a period-close root, …), when FinAI recorded one. Also part of the hash |
| `content` | no | The rest of the receipt, when the tenant publishes content (section 2.2) |

### 2.2 `content`

Every remaining field the `queryId` hashes, exactly as hashed. With `content` present, the record holds every input of section 3: the nonce is the first 32 characters of `queryId`, and `timestampMs` follows from `executedAt`.

| Field | Type | Description |
|---|---|---|
| `userId` | string | Who ran the query |
| `toolName` | string | The tool that ran it, e.g. `SqlPlugin-execute_sql` |
| `query` | string | The SQL |
| `summary` | string | The summary FinAI recorded. Empty string when none |
| `resultPayload` | string | The result **as the stored string**, not parsed JSON: the hash covers its exact characters. Empty string when none |
| `rowCount` | integer | Rows returned |
| `isPlainPostgresMcp` | boolean | Whether the query came through the plain PostgreSQL MCP tool |

All fields are required when `content` is present, so the record can't silently drop one and still look complete.

Example with content (vector 1 of section 3):

```json
{
  "version": 3,
  "type": "query-receipt",
  "schema": "obc.query-receipt/1",
  "data": {
    "queryId": "0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac",
    "algorithm": "obc-finai-receipt-v1",
    "originOrganizationId": 7,
    "executedAt": "2025-12-02T00:00:00.123Z",
    "content": {
      "userId": "user-1",
      "toolName": "SqlPlugin-execute_sql",
      "query": "SELECT 1",
      "summary": "one row",
      "resultPayload": "[{\"x\":1}]",
      "rowCount": 1,
      "isPlainPostgresMcp": false
    }
  }
}
```

Without content, the same record has no `content` member.

**Publishers must refuse a receipt whose `queryId` doesn't carry a hash or doesn't match the receipt** (legacy bare-GUID receipts are not anchored): anchoring it would certify content nobody can check. With content, the published fields are the ones that matched.

## 3. The `queryId` algorithm (`obc-finai-receipt-v1`)

Frozen: every `queryId` already handed out is checked against it.

```
nonce   = 32 lowercase hex characters (a random GUID without dashes)
fields  = "obc-finai-receipt-v1", nonce, originOrganizationId, dataReference, userId, toolName,
          query, summary, resultPayload, rowCount, isPlainPostgresMcp, timestampMs
content = for each field f, in that order:  decimal(len16(f)) ‖ ":" ‖ f ‖ "\n"
queryId = nonce ‖ first 32 hex characters of lowercase hex( SHA-256( utf8(content) ) )
```

- `len16(f)` is the length in **UTF-16 code units** (a .NET `string.Length`), not bytes or code points. A character outside the Basic Multilingual Plane, such as an emoji, counts as 2.
- A missing value is the empty string: `originOrganizationId` on receipts made before origins were recorded, `dataReference` when none was recorded, and a null `summary` or `resultPayload`.
- `originOrganizationId` and `rowCount` are invariant decimal integers. `isPlainPostgresMcp` is `1` or `0`.
- `timestampMs` is the execution time in UTC as whole milliseconds **since 0001-01-01T00:00:00Z** (.NET `UtcTicks / 10000`), not since the Unix epoch: Unix milliseconds + `62135596800000`. The stored value is truncated to milliseconds. Both vectors below run at `2025-12-02T00:00:00.123Z`.
- A `queryId` is 64 lowercase hex characters. Anything else carries no hash.

Test vectors:

| | Vector 1 | Vector 2 |
|---|---|---|
| nonce | `0123456789abcdef0123456789abcdef` | `fedcba9876543210fedcba9876543210` |
| originOrganizationId | `7` | `7` |
| dataReference | (none) | `sync:42` |
| userId | `user-1` | `user-1` |
| toolName | `SqlPlugin-execute_sql` | `SqlPlugin-execute_sql` |
| query | `SELECT 1` | `SELECT 'café' AS name` |
| summary | `one row` | `accents: café 😀` |
| resultPayload | `[{"x":1}]` | `[{"name":"café"}]` |
| rowCount | `1` | `1` |
| isPlainPostgresMcp | `0` | `1` |
| timestampMs | `63900230400123` | `63900230400123` |
| **queryId** | `0123456789abcdef0123456789abcdef910d254e6429577680eaf521e76642ac` | `fedcba9876543210fedcba987654321007bbaa3c9803a844a48265203b109a98` |

## 4. Verifying a receipt

An auditor holds a report citing `queryId`s and knows the organization's publisher P (the report names it once). For each `queryId`, without FinAI:

1. **Find the record.** Compute `d` (section 2) and the v3 lookup key `k` of `d` under P.
   - Batched: fetch `{base}/{k}.index.json` through P's location account ([v4 section 6](../../../../v4/README.md#6-key-index)) and take its `h`.
   - Anchored individually: list the transactions to `k` (v3 section 3.3).
2. **Verify the record** as any v3 record, or batched record ([v4 section 8](../../../../v4/README.md#8-verification-protocol)). This shows the record existed, signed by P, no later than the anchor time.
3. **Check it is the receipt cited:** `data.queryId` equals the `queryId`.
4. **Check the content:**
   - With `content`: recompute the `queryId` from `data` (section 3). It must equal `data.queryId`. The SQL and result in the record are then the ones the `queryId` was handed out for.
   - Without `content`: get the full receipt from FinAI (e.g. with `get_sql_query_audit`) or another copy, recompute its `queryId`, and check that `originOrganizationId`, `executedAt` and `dataReference` match `data` (absent in `data` means absent in the receipt).

## 5. Privacy

- **Without content**, nothing in `data` describes what was queried or what it returned. The `queryId` hash is salted with a random nonce, so the content can't be confirmed by guessing.
- **With content**, the SQL, the result and the user ID are readable by anyone who can read the off-chain files. Results can contain any data the organization holds, including personal data. Publishing content is the tenant's choice, per tenant; publishers default to no content.
- Anchoring is permanent and published files can be copied. Deleting a record file later makes it unverifiable but can't recall content already published. Tenants subject to erasure requests should not publish content.
- `executedAt` and `originOrganizationId` are always visible to anyone with the off-chain files: when FinAI was used, and for which organization.
- Anchored in v4 batches, the chain doesn't show how many queries were run.
