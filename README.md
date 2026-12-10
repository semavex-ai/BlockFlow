# Semavex.BlockFlow

Tamper-evident, encrypted data history for .NET and PostgreSQL, with erasure that doesn't break the history.

> **Status: preview.** Version 2.0 is a rewrite, published as previews for evaluation and review.
> Its storage format and API can still change before 2.0.0, so don't use it in production yet. The
> old `BlockFlow.Core` 1.x package is discontinued (see [Version 1](#version-1)).

## What it does

- **Encrypted fields.** Mark sensitive properties with `[Encrypted]`; they're stored with AES-256-GCM.
- **Tamper-evident history.** Every change is appended to a keyed hash chain, so edits, deletions,
  insertions and reordering are detected.
- **External checkpoints.** Fingerprints of the chain are published to storage that database
  administrators can't change (S3 Object Lock first). Even an insider holding the keys can't rewrite
  history older than the last checkpoint without it being detected.
- **Erasure without breaking the chain.** Destroying a record's key makes its data permanently
  unreadable, while the history still verifies.
- **Verification reports.** One call checks every table and reports exactly what was changed, and where.
- **Queryable.** Filter, sort and page by unencrypted fields in the database; `[Indexed]` ones get an
  index that queries use.
- **Fits into your application.** Optimistic concurrency with a `[Version]` property, and writes that
  join your own database transactions.

See it working in the [sample application](https://github.com/semavex-ai/BlockFlow/tree/main/samples/PaymentsApi),
and what it protects against in the [threat model](https://github.com/semavex-ai/BlockFlow/blob/main/docs/threat-model.md).

## Packages

| Package | Purpose |
|---|---|
| `Semavex.BlockFlow` | Core: configuration, entity model, encryption, the hash chain and verification. Database-independent. |
| `Semavex.BlockFlow.PostgreSql` | PostgreSQL provider. Install this one; it brings in the core. |
| `Semavex.BlockFlow.Anchors.S3` | Stores checkpoints in Amazon S3, or a compatible service, with Object Lock. |

## Quick start

```shell
dotnet add package Semavex.BlockFlow.PostgreSql --prerelease
```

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

Given a connection string, `UsePostgreSql` connects Npgsql to your application's logging, and Npgsql
logs every SQL statement it runs at Information level. It logs the SQL text only, never parameter values, so no data or keys
reach your logs. To keep the statements out of them, raise Npgsql's level in `appsettings.json`:

```json
"Logging": {
  "LogLevel": {
    "Npgsql": "Warning"
  }
}
```

The [Payments API sample](https://github.com/semavex-ai/BlockFlow/tree/main/samples/PaymentsApi) puts all of this together in an ASP.NET Core API,
including the features below.

## Queries

Queries run in the database, over each entity's current state:

```csharp
var page = await store.Query<Payment>()
    .Where(payment => payment.AccountId == accountId && payment.Amount >= 100)
    .OrderByDescending(payment => payment.CreatedAt)
    .Skip(50)
    .Take(25)
    .ToListAsync();

var large = await store.Query<Payment>().Where(payment => payment.Amount >= 10_000).CountAsync();
```

They can filter and sort by the key, the `[Version]` property and unencrypted properties that are
strings, characters, GUIDs, booleans, numbers, enums, dates or times, including their nullable forms.
Filters support `==`, `!=`, `&&`, `||`, `!`, null checks, `values.Contains(payment.Property)` and,
except on text, GUIDs and enums stored as names, `<`, `<=`, `>` and `>=`. Anything else throws
`NotSupportedException` as soon as you call `Where`, rather than running a different query.

- **Results match C#.** Comparisons with null behave as they would in memory: `payment.Note != "x"`
  includes payments without a note, and `payment.Fee > 5` excludes them.
- **`[Indexed]` properties get an index on exactly the expression queries use.** Indexes follow the
  model: if a property's type changes or it loses `[Indexed]`, `EnsureBlockFlowSchemaAsync`
  replaces or drops its index.
- **Dates and times compare as instants**, to the microsecond. A `DateTime` without a time zone is
  read as UTC.
- **Text sorts by the database's collation.** Nulls come last when ascending. Ties are broken by key,
  so pages are stable.
- **`[Encrypted]` properties can't be queried**: the database only holds their ciphertext. Results are
  decrypted like `FindAsync`, which unwraps one data key per entity, so page large results.

Like reads, queries trust the unencrypted properties stored in the database. Verification detects
if they were changed.

## Concurrency

Add an `int` property marked `[Version]` to an entity, and updates check that nobody changed it since
you read it:

```csharp
public sealed class Payment
{
    public Guid Id { get; set; }

    [Version]
    public int Version { get; set; }

    // ...
}

var payment = await store.FindAsync<Payment>(id);   // payment.Version is 3
payment.Status = PaymentStatus.Settled;
await store.UpdateAsync(payment);                   // throws ConcurrencyConflictException if it's no longer at 3
```

BlockFlow sets the property on every read and write. It's the entity's version in the ledger, so it
isn't stored with its data. `DeleteAsync(key, expectedVersion)` checks it for deletions. In an HTTP
API it makes a natural ETag: the sample answers `412 Precondition Failed` when `If-Match` is stale.
Without a `[Version]` property, the last write wins.

## Transactions

BlockFlow's writes can join your own transaction, so they commit or roll back together with your
changes:

```csharp
await using var connection = await dataSource.OpenConnectionAsync();
await using var transaction = await connection.BeginTransactionAsync();

await store.WithTransaction(transaction).UpdateAsync(payment);
await AddToBalanceAsync(transaction, payment.AccountId, payment.Amount); // your own SQL

await transaction.CommitAsync();
```

- **BlockFlow never commits or rolls back your transaction.** If one of its writes fails, it undoes
  just that write, so the transaction stays usable.
- **Reads and queries through the returned store see the transaction's uncommitted changes.**
- **The transaction must be on BlockFlow's database, at the default READ COMMITTED isolation level.**
  Writes in stricter transactions are refused.
- **Keep these transactions short.** Writes to an entity type take turns, and a write holds its
  turn until your transaction ends.

With Entity Framework Core, pass `context.Database.CurrentTransaction.GetDbTransaction()`.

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

- .NET 10
- PostgreSQL 14 or later (tested with PostgreSQL 18)

## Building from source

You need the .NET 10 SDK and Docker (the integration tests start PostgreSQL and an S3-compatible
server in containers).

```shell
dotnet build
dotnet test
```

## Security

The [threat model](https://github.com/semavex-ai/BlockFlow/blob/main/docs/threat-model.md) describes exactly what BlockFlow protects against, and
what it doesn't. To report a vulnerability, see [SECURITY.md](https://github.com/semavex-ai/BlockFlow/blob/main/SECURITY.md).

Version 2.0 is open for external security review. If you'd like to review it, start with the
[review brief](https://github.com/semavex-ai/BlockFlow/blob/main/docs/security-review.md).

## Version 1

The original `BlockFlow.Core` 1.x package is discontinued and won't receive fixes. Version 2 is a
rewrite and can't read data written by version 1. The v1 source is kept under the `v1.0.3` tag.

## License

[Apache License 2.0](https://github.com/semavex-ai/BlockFlow/blob/main/LICENSE). Copyright 2026 Semavex Technologies Inc.
