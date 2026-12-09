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

**Built so far:** configuration, entity registration and validation, and database schema setup.
Encryption, the hash chain, verification and checkpoints are the next milestones.

## Packages

| Package | Purpose |
|---|---|
| `Semavex.BlockFlow` | Core: configuration, entity model, and (coming) encryption and verification. Database-independent. |
| `Semavex.BlockFlow.PostgreSql` | PostgreSQL provider. Install this one; it brings in the core. |

## Quick start

```csharp
using Semavex.BlockFlow;

builder.Services.AddBlockFlow(blockFlow => blockFlow
    .UsePostgreSql(builder.Configuration.GetConnectionString("Ledger")!)
    .AddEntity<Payment>());

var app = builder.Build();

// Creates BlockFlow's schema and tables if needed. Safe to run on every startup.
await app.Services.EnsureBlockFlowSchemaAsync();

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

## Requirements

- .NET 8 or .NET 10
- PostgreSQL (tested with PostgreSQL 18)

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
