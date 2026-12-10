# Semavex.BlockFlow threat model

This document says what BlockFlow protects, against whom, and what it doesn't. It describes
version 2.0. If you find a gap between it and what BlockFlow does, please report it as described in
[SECURITY.md](../SECURITY.md).

## What BlockFlow is

BlockFlow is a library that runs inside your application. It stores entities in PostgreSQL, in three
tables per entity type, and checkpoints in an external anchor:

| Stored | Where | Protection |
|---|---|---|
| Every change, in order | `<entity>_ledger` | Encrypted payload, keyed hash chain, append-only triggers |
| Each entity's current state | `<entity>` | `[Encrypted]` properties encrypted; the rest in plain JSON |
| Each entity's data key | `<entity>_keys` | Wrapped by the master key |
| The chain key | `blockflow_chain_key` | Wrapped by the master key |
| Checkpoints | The anchor, such as S3 with Object Lock | HMAC; the anchor's own write protection |

The master key never touches the database. It's held by an `IBlockFlowKeyProvider`: in application
memory with `LocalKeyProvider`, or in a key management service with your own provider.

## Adversaries

| | Who | Can | Doesn't have |
|---|---|---|---|
| **A1** | Someone who reads the database: a stolen backup, a leaked dump, read-only SQL injection, a curious analyst | Read every table | Keys, write access |
| **A2** | Someone who writes to the database: a database administrator, a compromised database account, SQL injection | Read and change every table, disable triggers, restore old backups | The master key |
| **A3** | An insider with the master key and database write access: an operator with access to the secrets and the database | Everything A2 can, plus decrypt everything and compute valid chain values | Write access to the anchor's locked objects |
| **A4** | Someone in control of the running application: remote code execution, a malicious dependency | Everything the application can do, with its keys | Write access to the anchor's locked objects |
| **A5** | The anchor's administrator, such as the AWS account's owner | Read the anchor, add objects, upload new versions | Changing or deleting locked objects before their retention ends (S3 compliance mode) |

## What BlockFlow guarantees

### Confidentiality of `[Encrypted]` properties

**Against A1 and A2.** Each entity has its own random 256-bit data key, wrapped by the master key
with AES-256-GCM. `[Encrypted]` properties in the current state, and the whole entity in every ledger
entry, are encrypted with AES-256-GCM under that data key, with a random 96-bit nonce per encryption.

Every ciphertext is bound by its associated data to its schema, table, entity key and version, and
to whether it's a ledger payload or a current state. A ciphertext copied to another entity, table,
version or role fails to decrypt, and reads report it as a `DataIntegrityException`.

**Not against A3 or A4**, who hold the master key or can use it.

### Integrity of history

**Against A2.** Every change appends a ledger entry. Its hash covers every field, including the
encrypted payload, schema, table, position and timestamp. Each entry's chain value is
HMAC-SHA256(chain key, previous chain value ‖ entry hash), and the chain key is random and wrapped by
the master key. Without it, A2 can't produce valid chain values, so verification detects:

- changed, inserted, removed or reordered entries;
- entries copied between tables or schemas;
- histories that aren't possible, such as an update after a deletion or skipped versions;
- current states and data keys that don't match the latest ledger entry, including changes to
  unencrypted properties, and erased keys that were restored;
- a deleted or replaced chain key.

The triggers that reject updates and deletes on the ledger only guard against mistakes. A2 can
disable them, and detection doesn't depend on them.

**Removal of the newest entries** together with every trace of them (the current state and data
keys) leaves a valid, shorter chain. Checkpoints detect it: see below.

**Against A3.** A3 can compute valid chain values, so can rewrite or remove entries and recompute the
chain from there on. Only checkpoints detect this, and only for entries a checkpoint covers.

### Checkpoints

A checkpoint records each ledger's length and latest chain value, with an HMAC-SHA256 under a key
derived from the chain key. Verification compares the ledger with every authentic checkpoint in the
anchor. Without the chain key, A5 can't create a checkpoint that verification accepts, and with S3
Object Lock in compliance mode A5 can't change or delete existing ones before their retention ends.
A new version uploaded over a checkpoint is reported, and the original is used.

So, as long as the anchor holds checkpoints that A2 and A3 can't remove:

- **A2 and A3** can't remove or rewrite entries older than the newest checkpoint without detection,
  including by restoring the whole database from an older backup;
- **A3** can still rewrite or remove entries newer than the newest checkpoint. The checkpoint
  interval bounds that window.

### Erasure

`EraseAsync` deletes the entity's wrapped data key and its current state. Without the data key, its
ledger entries can't be decrypted by anyone, including A3. The ledger itself isn't changed, so the
chain still verifies.

Erasure removes BlockFlow's copies of the key. The data stays readable wherever the wrapped key
survives, together with the master key that unwraps it:

- **database backups, replicas and exports** made before the erasure;
- **anything that cached the decrypted data**: your application's caches, logs, search indexes and
  analytics copies;
- **key management services** that keep versions of keys, if your provider stores data keys there.

Erasure is crypto-shredding: it's as complete as the removal of those copies.

### Queries and SQL

Every query value is bound as a typed parameter, and every identifier comes from your model and is
validated. Queries can't use `[Encrypted]` properties.

## What BlockFlow doesn't protect against

**A compromised application (A4).** Code running in your application can read decrypted data and
make any change your application could. BlockFlow records those changes faithfully: the history
shows them, but nothing distinguishes them from legitimate ones. A4 can also run verification and
report a clean result. Run verification from a separate, trusted job, and alert on its findings.

**Reads before verification.** Reads and queries don't check the current state against the ledger.
A2 can change unencrypted properties, or put back an earlier current state from a backup, and reads
and queries return it until verification runs. `[Encrypted]` properties are authenticated on every
read, but an earlier version restored as a whole decrypts. Decisions that depend on integrity should
read the history, or follow a successful verification.

**Unencrypted data and metadata.** A1 can read:

- keys, unencrypted properties and their indexes. Don't use personal data as keys, and mark every
  sensitive property `[Encrypted]`;
- the number of entities, their versions, when each changed, and the kind of each change;
- the length of each ciphertext, which reveals the length of what's encrypted;
- which entities were erased, and when.

**Availability.** A2 can delete or corrupt data. Verification reports it, but BlockFlow can't restore
it: keep backups. Losing the master key makes every encrypted value unreadable: keep it backed up.

**Timestamps.** `RecordedAt` comes from the application's clock. It's covered by the chain, so A2
can't change it, but A3 and A4 can record any time they like. Checkpoints give an upper bound: an
entry covered by a checkpoint existed when it was created.

**Checkpoints that stop, or expire.** BlockFlow doesn't notice if checkpoints stop being created.
Once a checkpoint's retention ends, the history it covered is protected only by the chain again.
Monitor that checkpoints keep arriving, and choose a retention as long as you need to prove history.

**The key provider and the machine.** The master key's protection is the key provider's:
`LocalKeyProvider` holds it in application memory. Decrypted values are ordinary .NET objects, and
strings can't be wiped from memory. Memory dumps, swap files and side channels are out of scope.

**The file system anchor.** `FileSystemAnchor` is for development and tests: anyone who can write to
its directory can delete checkpoints.

## Assumptions

BlockFlow's guarantees hold when:

1. The master key is kept out of the database and its backups, and out of reach of database
   administrators.
2. The anchor is controlled by different people than the database, and its objects can't be deleted
   before their retention ends, such as S3 Object Lock in compliance mode.
3. Verification runs regularly, from an environment the application can't tamper with, and someone
   acts on its findings.
4. Someone monitors that checkpoints keep being created.
5. .NET's implementations of AES-GCM, HMAC-SHA256, SHA-256 and its random number generator are
   correct.

## Cryptography in brief

| Purpose | Construction |
|---|---|
| Data keys, chain key | 256-bit random keys from the operating system's cryptographic generator |
| Wrapping keys (`LocalKeyProvider`) | AES-256-GCM under the master key, bound to the key's schema, table and entity key, or schema |
| `[Encrypted]` properties and ledger payloads | AES-256-GCM, random 96-bit nonce, 128-bit tag, bound to schema, table, entity key, version and role |
| Ledger entry hash | SHA-256 over a fixed, domain-separated binary encoding of every field |
| Chain | HMAC-SHA256(chain key, previous chain value ‖ entry hash) |
| Checkpoint authenticity | HMAC-SHA256 under HMAC-SHA256(chain key, label), over a fixed binary encoding |

Each data key encrypts two values per version of its entity, far below the limits of random nonces
with AES-GCM.
