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
- **Queryable.** Unencrypted fields stay queryable, and `[Indexed]` ones get a database index.

**Built so far:** configuration, encrypted storage with per-entity keys, the hash chain, history
and erasure. Verification reports and external checkpoints are the next milestone; querying by
unencrypted fields comes after that.

## Packages

| Package | Purpose |
|---|---|
| `Semavex.BlockFlow` | Core: configuration, entity model, encryption and the hash chain. Database-independent. |
| `Semavex.BlockFlow.PostgreSql` | PostgreSQL provider. Install this one; it brings in the core. |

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
Checking the whole chain, and the current state against it, is the verification milestone.

**Erasure** destroys the entity's data key. Its current state is removed and every version in the
ledger becomes permanently unreadable, but the ledger itself is untouched, so the chain still
verifies. Copies in database backups remain readable until those backups expire.

**Keys are stored unencrypted**, since they identify entities. Don't use personal data, such as
email addresses, as keys.

## Requirements

- .NET 8 or .NET 10
- PostgreSQL 14 or later (tested with PostgreSQL 18)

## Building from source

You need the .NET 10 SDK, the .NET 8 runtime (to run the .NET 8 tests) and Docker (the integration
tests start PostgreSQL in a container).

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
