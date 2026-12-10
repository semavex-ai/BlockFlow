# Semavex.BlockFlow

Tamper-evident, encrypted data history for .NET and PostgreSQL, with erasure that doesn't break the history.

> **Status: in development.** Version 2.0 is being rebuilt from scratch and isn't ready for
> production use or published to NuGet yet. The old `BlockFlow.Core` 1.x package is discontinued
> (see [Version 1](#version-1)).

## What 2.0 will do

- **Encrypted fields.** Mark sensitive properties with `[Encrypted]`; they're stored with AES-256-GCM.
- **Tamper-evident history.** Every change is appended to a keyed hash chain, so edits, deletions,
  insertions and reordering are detected.
- **External checkpoints.** Fingerprints of the chain are published to storage that database
  administrators can't change (S3 Object Lock first). Even an insider holding the keys can't rewrite
  history older than the last checkpoint without it being detected.
- **Erasure without breaking the chain.** Destroying a record's key makes its data permanently
  unreadable, while the history still verifies.
- **Verification reports.** One call checks every table and reports exactly what was changed, and where.
- **Queryable.** Unencrypted fields stay queryable, and `[Indexed]` ones get a database index.

**Built so far:** configuration, encrypted storage with per-entity keys, the hash chain, history,
erasure, verification and checkpoints in S3 Object Lock. Querying by unencrypted fields is the next
milestone.

## Packages

| Package | Purpose |
|---|---|
| `Semavex.BlockFlow` | Core: configuration, entity model, encryption, the hash chain and verification. Database-independent. |
| `Semavex.BlockFlow.PostgreSql` | PostgreSQL provider. Install this one; it brings in the core. |
| `Semavex.BlockFlow.Anchors.S3` | Stores checkpoints in Amazon S3, or a compatible service, with Object Lock. |

## Quick start

```csharp
using Semavex.BlockFlow;

// A random 32-byte master key from your secret store, never from the database.
var masterKey = Convert.FromBase64String(builder.Configuration["BlockFlow:MasterKey"]!);

builder.Services.AddBlockFlow(blockFlow => blockFlow
    .UsePostgreSql(builder.Configuration.GetConnectionString("Ledger")!)
    .UseKeyProvider(new LocalKeyProvider("2026-12", masterKey))
    .AddEntity<Payment>());

var app = builder.Build();

// Creates BlockFlow's schema and tables if needed. Safe to run on every startup.
await app.Services.EnsureBlockFlowSchemaAsync();

// Then, wherever you need it:
var store = app.Services.GetRequiredService<IBlockFlowStore>();

await store.InsertAsync(new Payment { Id = paymentId, AccountId = "acc-1", Amount = 10, CardNumber = "4111..." });
var payment = await store.FindAsync<Payment>(paymentId);
var history = await store.GetHistoryAsync<Payment>(paymentId); // every version, oldest first
await store.EraseAsync<Payment>(paymentId);                      // all versions become unreadable

public sealed class Payment
{
    public Guid Id { get; set; }

    [Indexed]
    public string AccountId { get; set; } = "";

    public decimal Amount { get; set; }

    [Encrypted]
    public string CardNumber { get; set; } = "";
}
```

If your team applies database changes itself, get the SQL from
`IBlockFlowSchema.GenerateScript()` instead of calling `EnsureBlockFlowSchemaAsync`.

Create a master key with `LocalKeyProvider.GenerateKey()`. To keep master keys in a key management
service instead, implement `IBlockFlowKeyProvider`.

## How data is stored

Each entity type gets three tables:

- **`payment_ledger`**: every change, appended and never modified. Each entry holds the whole entity,
  encrypted, and is linked to the previous entry by an HMAC-SHA256 chain. Triggers reject updates,
  deletes and truncation; changes made around them break the chain.
- **`payment`**: the current state of each entity, for fast reads. Unencrypted properties are kept as
  queryable JSON; `[Encrypted]` ones are encrypted.
- **`payment_keys`**: each entity's own data key, encrypted ("wrapped") with your master key.

Encryption is AES-256-GCM. Every ciphertext is bound to its schema, table, entity key and version, so
reads detect ciphertext that was altered, copied from another entity or paired with another version.
[Verification](#verification) checks the whole chain, and the current state against it.

**Erasure** destroys the entity's data key. Its current state is removed and every version in the
ledger becomes permanently unreadable, but the ledger itself is untouched, so the chain still
verifies. Copies in database backups remain readable until those backups expire.

**Keys are stored unencrypted**, since they identify entities. Don't use personal data, such as
email addresses, as keys.

## Verification

`IBlockFlowAuditor` checks everything BlockFlow stored and reports whatever doesn't verify:

```csharp
var auditor = app.Services.GetRequiredService<IBlockFlowAuditor>();
var report = await auditor.VerifyAsync();

foreach (var finding in report.Findings)
{
    logger.LogCritical("{Kind} in {Table} at entry {Sequence}: {Message}",
        finding.Kind, finding.Table, finding.Sequence, finding.Message);
}
```

For each entity type it checks that:

- the ledger has no missing entries, every entry matches its hash and the chain is unbroken;
- each entity's versions are consecutive and its changes come in a possible order (nothing is
  updated after it was deleted, for example);
- each entity's current state and data key agree with its latest ledger entry. It also decrypts the
  current state and compares it with the ledger, which catches edits to unencrypted properties.
  That unwraps one data key per entity; turn it off with `VerificationOptions.CompareCurrentState`
  if that's too slow or costly with your key management service;
- the ledger matches every [checkpoint](#checkpoints).

Tampering is reported as findings, never thrown, and each finding names its table, ledger entry or
entity. Verification reads a consistent snapshot of each table, so the application can keep writing, but
it reads every row: run it in the background, such as nightly.

## Checkpoints

The hash chain on its own can't detect two things: removal of the newest entries along with every
trace of them, and a rewrite by someone who holds the keys and recomputes the chain. Checkpoints
close both gaps. A checkpoint records each ledger's length and latest chain value, authenticated with
a key derived from the chain key, and is stored where the database's administrators can't change it.

```csharp
builder.Services.AddBlockFlow(blockFlow => blockFlow
    .UsePostgreSql(builder.Configuration.GetConnectionString("Ledger")!)
    .UseKeyProvider(new LocalKeyProvider("2026-12", masterKey))
    .UseS3ObjectLockAnchor(s3Client, anchor =>
    {
        anchor.BucketName = "acme-blockflow-checkpoints";
        anchor.Retention = TimeSpan.FromDays(7 * 365);
    })
    .CreateCheckpointsEvery(TimeSpan.FromMinutes(15))
    .AddEntity<Payment>());
```

`CreateCheckpointsEvery` runs a hosted service that creates a checkpoint on that interval, skipping
intervals in which nothing changed. To create them yourself instead, such as from a scheduled job,
call `IBlockFlowAuditor.CreateCheckpointAsync()`.

**The S3 anchor** never overwrites a checkpoint and stores each one with an Object Lock retention
period. In the default compliance mode nobody, including the account's root user, can change or
delete a checkpoint before its retention ends. If someone uploads a new version over one,
verification reports it and keeps using the original. The bucket must be created with Object Lock
enabled. The application needs `s3:PutObject` and `s3:PutObjectRetention` to create checkpoints, and
`s3:ListBucketVersions` and `s3:GetObjectVersion` to verify them.

For development and tests, `UseAnchor(new FileSystemAnchor(directory))` stores checkpoints as files.
Anyone who can write to that directory can delete them, so it protects nothing in production.

What checkpoints don't cover:

- **Changes since the last checkpoint.** Someone with the keys can rewrite or remove entries newer
  than the last checkpoint without detection. The checkpoint interval bounds that window.
- **Checkpoints that stop.** BlockFlow doesn't notice if checkpoints stop being created, for example
  because the application was compromised. Monitor that they keep arriving.
- **Expired checkpoints.** Once a checkpoint's retention ends it can be deleted, and the history it
  covered is protected only by the chain again. Choose a retention at least as long as you need to
  prove the history.

## Requirements

- .NET 8 or .NET 10
- PostgreSQL 14 or later (tested with PostgreSQL 18)

## Building from source

You need the .NET 10 SDK, the .NET 8 runtime (to run the .NET 8 tests) and Docker (the integration
tests start PostgreSQL and an S3-compatible server in containers).

```shell
dotnet build
dotnet test
```

## Security

To report a vulnerability, see [SECURITY.md](SECURITY.md). A threat model describing exactly what
BlockFlow protects against, and what it doesn't, will ship with 2.0.

## Version 1

The original `BlockFlow.Core` 1.x package is discontinued and won't receive fixes. Version 2 is a
rewrite and can't read data written by version 1. The v1 source is kept under the `v1.0.3` tag.

## License

[Apache License 2.0](LICENSE). Copyright 2026 Semavex Technologies Inc.
