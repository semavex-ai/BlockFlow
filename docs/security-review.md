# Security review brief

Thank you for reviewing BlockFlow. This brief tells you what to review, which claims to try to
break, and where each one lives in the code. The claims themselves are in the
[threat model](threat-model.md); read it first. It defines the adversaries A1 to A5 used below.

## What to review

| | |
|---|---|
| Version | `2.0.0-preview.1`, tag [`v2.0.0-preview.1`](https://github.com/semavex-ai/BlockFlow/tree/v2.0.0-preview.1). Since then, `main` has one code change: the fix for question 10 ([#8](https://github.com/semavex-ai/BlockFlow/pull/8)). You can review either. |
| Packages | `Semavex.BlockFlow` (core), `Semavex.BlockFlow.PostgreSql`, `Semavex.BlockFlow.Anchors.S3` |
| Language | C# on .NET 10 |
| Cryptography | .NET's `System.Security.Cryptography` only: `AesGcm`, `HMACSHA256`, SHA-256 and `RandomNumberGenerator`. No third-party cryptography. |
| Other dependencies | Npgsql, AWSSDK.S3, Microsoft.Extensions.* abstractions |
| Size | About 6,200 lines in `src`, including comments. The files listed below hold the security-critical code: about 3,600 lines. |

BlockFlow is a library that runs inside an application. It's not a service: there's no network
surface of its own. What it protects is data in PostgreSQL, and the history of that data, against
people who can read or change the database.

## The claims to break

Each row is a guarantee from the threat model, the adversary it holds against, and where it's
enforced. The tests listed already try the obvious attacks; we're most interested in what they miss.

| # | Claim | Against | Enforced in | Tested in |
|---|---|---|---|---|
| C1 | `[Encrypted]` properties can't be read without the master key. | A1, A2 | [`AeadCipher`](../src/Semavex.BlockFlow/Security/AeadCipher.cs), [`LocalKeyProvider`](../src/Semavex.BlockFlow/Keys/LocalKeyProvider.cs), [`BlockFlowStore`](../src/Semavex.BlockFlow/BlockFlowStore.cs) (`WriteVersionAsync`, `MaterializeAsync`, `GetHistoryAsync`) | `CryptographyTests`, `StoreTests` |
| C2 | A ciphertext or wrapped key copied to another entity, table, version, schema or role doesn't decrypt. | A2 | [`KeyContexts`](../src/Semavex.BlockFlow/Security/KeyContexts.cs) | `CryptographyTests`, `VerificationTests` |
| C3 | Any change to the history is detected: entries changed, inserted, removed, reordered or copied between tables, impossible histories, and current states or data keys that don't match the history. | A2 | [`LedgerHasher`](../src/Semavex.BlockFlow/Security/LedgerHasher.cs), [`HashEncoding`](../src/Semavex.BlockFlow/Security/HashEncoding.cs), [`ChainKeyStore`](../src/Semavex.BlockFlow/Security/ChainKeyStore.cs), [`BlockFlowAuditor`](../src/Semavex.BlockFlow/BlockFlowAuditor.cs) (`VerifyLedgerAsync`, `VerifyHistoriesAsync`, `VerifySnapshotAsync`) | `VerificationTests` |
| C4 | History older than the newest checkpoint can't be rewritten or removed, even with the keys, and checkpoints can't be forged without the chain key. | A2, A3, A5 | [`CheckpointDocument`](../src/Semavex.BlockFlow/Security/CheckpointDocument.cs), [`BlockFlowAuditor`](../src/Semavex.BlockFlow/BlockFlowAuditor.cs) (`CreateCheckpointAsync`, `ReadCheckpointsAsync`, `VerifyLedgerAsync`), [`S3ObjectLockAnchor`](../src/Semavex.BlockFlow.Anchors.S3/S3ObjectLockAnchor.cs) | `CheckpointTests`, `VerificationTests`, `S3ObjectLockAnchorTests` |
| C5 | Once erased, an entity's data can't be decrypted by anyone, while the history still verifies. An erased key that's put back is detected. | A3 (after erasure) | [`BlockFlowStore`](../src/Semavex.BlockFlow/BlockFlowStore.cs) (`EraseAsync`), [`BlockFlowAuditor`](../src/Semavex.BlockFlow/BlockFlowAuditor.cs) (`VerifySnapshotAsync`) | `StoreTests`. No test puts an erased key back yet. |
| C6 | Nothing passed to BlockFlow can run unintended SQL. | Callers of the API | [`Identifier`](../src/Semavex.BlockFlow/Model/Identifier.cs), [`QueryTranslator`](../src/Semavex.BlockFlow/Querying/QueryTranslator.cs), [`PostgreSqlQuerySql`](../src/Semavex.BlockFlow.PostgreSql/PostgreSqlQuerySql.cs), [`PostgreSqlSchemaScript`](../src/Semavex.BlockFlow.PostgreSql/PostgreSqlSchemaScript.cs), [`PostgreSqlEntitySql`](../src/Semavex.BlockFlow.PostgreSql/PostgreSqlEntitySql.cs) | `IdentifierTests`, `QueryTranslatorTests`, `QueryTests` |

Writes are serialized per table in [`PostgreSqlStorage`](../src/Semavex.BlockFlow.PostgreSql/PostgreSqlStorage.cs).
A race there could fork or corrupt the chain, so it belongs to C3.

## Questions we'd like answered

These are the places we're least sure of, or where we made a trade-off a reviewer might not
accept. They're a starting point, not a limit.

### Encryption and keys

1. **Nonce limits.** Every encryption uses AES-256-GCM with a random 96-bit nonce. Each entity's
   data key encrypts at most two values per version (the ledger payload, and the current state's
   `[Encrypted]` properties if it has any), and the master key wraps one key per entity. The
   `AeadCipher` remarks advise rotating master keys long before they wrap billions of keys. Is
   anything encrypted under one key more often than we think, and is that guidance enough?
2. **Associated data.** Contexts are UTF-8 strings such as
   `blockflow:ledger:{schema}:{table}:{version}:{entity key}`. Schema and table names are limited
   to `[a-z0-9_]`, and the entity key comes last because string keys may contain `:`. Can two
   different contexts produce the same bytes?
3. **What isn't authenticated.** The ciphertext's format byte isn't in the associated data (only
   the value 1 is accepted), and neither is the master key ID stored next to each wrapped key (the
   wrong ID selects a different key, so decryption fails). Is either a problem?
4. **One data key per entity.** An entity's data key covers all its versions, and stays the same
   when an entity is inserted again after a delete. Erasure is final: the history rules don't allow
   anything after `Erase`. Does reuse across versions, or the re-insert path, weaken C1, C2 or C5?
5. **Key handling.** Keys are zeroed after use where practical. The chain key is cached in memory
   for the life of the process. Memory disclosure is out of scope (see below), but tell us about
   anything that writes key material somewhere persistent.

### The ledger and the chain

6. **Encoding.** The entry hash is SHA-256 over a domain-separated encoding with length-prefixed
   fields: schema, table, sequence, entity key, version, change kind, timestamp in microseconds,
   and the encrypted payload (null encoded as length -1). Is it unambiguous?
7. **One chain key per schema.** All tables in a schema share a chain key, and each table's chain
   starts from 32 zero bytes. Cross-table splicing is meant to be prevented by the table name in
   every entry hash. Is that enough, or should each table have its own key?
8. **Verification chains from stored values.** Each entry is checked against the stored chain value
   of the entry before it, so one modified entry is reported on its own instead of breaking
   everything after it. Can that be used to hide a modification?
9. **Concurrent writers.** Writes take a per-table advisory lock and read the ledger head inside a
   READ COMMITTED transaction, and refuse any other isolation level. Writes can also join the
   application's own transaction through a savepoint. Can two writers ever append with the same
   head, or can a rolled-back write leave a trace that verification misreads?

### Verification and checkpoints

10. **The cached chain key (fixed on `main`).** In `2.0.0-preview.1`, a process keeps the chain key
    in memory once it has loaded it, and its verification uses that copy rather than the stored one.
    So when verification runs inside a long-running application, it doesn't report a deleted,
    modified or replaced chain key until the application restarts. [#8](https://github.com/semavex-ai/BlockFlow/pull/8)
    fixes it on `main`: verification now reads the stored key every time, and unwraps it again only
    when it has changed. Writers and checkpoint creation still use the cached key. Is anything else
    affected by that cache?
11. **A deleted chain key.** If A2 deletes the stored chain key, the next write by a process that
    hasn't loaded it creates a new one. From then on, earlier entries fail the chain check and every
    earlier checkpoint fails authentication. Verification reports all of this, but it ignores those
    checkpoints instead of comparing them. Is the result clear enough, and should writers refuse to
    create a new chain key once ledgers have entries?
12. **Verifying without the chain key.** If the chain key is missing, checkpoints are compared
    with the ledger without being authenticated, and the report shows the chain key as missing.
    Is there a combination of A2 and A5 that ends with a report that looks valid?
13. **What a checkpoint covers.** A checkpoint records every table that has entries at that time.
    A table's first entries aren't covered until the next checkpoint. Is anything else left
    uncovered?
14. **The S3 anchor.** Each checkpoint is one object, written with `If-None-Match: *` and an
    Object Lock retention date. When reading, the oldest version that isn't a deletion marker is
    used, and any later version or deletion marker is reported. Think about governance mode and its
    bypass, paginated version listings, and objects added under new names.

### SQL

15. **Literals built from the model.** Property names go into SQL as single-quoted literals, with
    quotes doubled, for example in index expressions. That relies on PostgreSQL's
    `standard_conforming_strings` being on, which has been the default since PostgreSQL 9.1.
    Should BlockFlow check the setting, or avoid literals altogether? Property names come from the
    application's own model, not from end users.

## Out of scope

The threat model lists what BlockFlow doesn't protect against. In short:

- an attacker in control of the running application (A4);
- reads and queries before verification: they don't check the current state against the history;
- what's stored unencrypted, and metadata such as counts, timing and ciphertext lengths;
- availability: deleted or corrupted data is detected, not restored;
- timestamps recorded by someone who holds the keys (A3, A4);
- checkpoints that stop being created, or whose retention ends;
- memory dumps, swap and side channels;
- `FileSystemAnchor`, which is for development and tests.

If you think one of these is a gap BlockFlow should close, we'd still like to hear it.

## Trying it

You need the .NET 10 SDK and Docker. The tests start PostgreSQL and an S3-compatible server in
containers:

```shell
git clone https://github.com/semavex-ai/BlockFlow.git
cd BlockFlow
git checkout v2.0.0-preview.1
dotnet test
```

The [Payments API sample](../samples/PaymentsApi) runs BlockFlow in an ASP.NET Core API against a
local PostgreSQL. Its README has a section on changing data with `psql` and watching verification
detect it, which is a good starting point for your own attacks.

## Reporting

Please report findings privately: open the repository's **Security** tab and choose **Report a
vulnerability**, as described in [SECURITY.md](../SECURITY.md). For each finding, tell us:

- which claim it breaks (C1 to C6), or which question it answers;
- the adversary it needs, using the threat model's A1 to A5;
- how to reproduce it;
- how severe you think it is, and a fix if you have one.

Findings that aren't vulnerabilities, such as design concerns and answers to the questions above,
can go in the same report. We'll credit reviewers in the release notes, unless you'd rather stay
anonymous.
