# Payments API sample

A small ASP.NET Core API that keeps payments in Semavex.BlockFlow. It shows:

- **Encrypted personal data.** A payer's name and IBAN are `[Encrypted]`. They live in their own
  `Payer` entity, so erasing a payer makes them unreadable everywhere while the payments stay.
- **Queries.** `GET /payments` filters by account, payer, status and date in PostgreSQL, on
  `[Indexed]` properties, and pages the results.
- **Optimistic concurrency.** `Payment.Version` is a `[Version]` property, sent to clients as the
  ETag. Settling or refunding requires it in `If-Match`, and answers 412 if the payment changed.
- **Shared transactions.** Settling or refunding also changes the account's balance, in the
  application's own table, in the same transaction as the payment.
- **History, erasure, checkpoints and verification.**

There's no authentication: don't deploy it.

## Run it

You need the .NET 10 SDK and Docker.

```shell
cd samples/PaymentsApi

# PostgreSQL 18, on port 55432 so it doesn't clash with a local install.
docker compose up -d

# A master key, kept in user secrets rather than in appsettings.json.
dotnet user-secrets set BlockFlow:MasterKey "$(dotnet run --no-launch-profile -- generate-key)"

dotnet run
```

The API listens on `http://localhost:5080`. [PaymentsApi.http](PaymentsApi.http) has every request,
in order, for Visual Studio, Rider or VS Code. With curl:

```shell
# A payer, then a payment.
curl -X POST localhost:5080/payers -H "Content-Type: application/json" \
  -d '{"name":"Ada Lovelace","iban":"GB82WEST12345698765432"}'
curl -X POST localhost:5080/payments -H "Content-Type: application/json" \
  -d '{"accountId":"acc-1","payerId":"<payer id>","amount":120.50,"currency":"EUR"}'

# Settle it with the ETag from the response, then try again with the same, now stale, one.
curl -i -X POST localhost:5080/payments/<payment id>/settle -H 'If-Match: "1"'   # 200, ETag "2"
curl -i -X POST localhost:5080/payments/<payment id>/settle -H 'If-Match: "1"'   # 412

curl localhost:5080/accounts/acc-1                      # balance 120.50
curl "localhost:5080/payments?accountId=acc-1&status=Settled"
curl localhost:5080/payments/<payment id>/history
curl localhost:5080/audit                               # "isValid": true
```

## See tampering detected

Change a payment's amount behind BlockFlow's back, as someone with database access could:

```shell
docker compose exec postgres psql -U payments -d payments -c \
  "UPDATE blockflow.payment SET attributes = jsonb_set(attributes, '{Amount}', '12050')"
curl localhost:5080/audit
```

The report is no longer valid. It names the table, the ledger entry and the payment:

```json
{
  "kind": "CurrentStateMismatch",
  "table": "payment",
  "message": "Payment '…': its current state differs from its latest ledger entry: it was modified outside BlockFlow.",
  "sequence": 5,
  "entityKey": "…"
}
```

Reads and queries trust the stored unencrypted properties until verification runs, so in a real
application run `/audit`'s check on a schedule and alert on findings.

## Things to change in a real application

- **The master key.** Keep it in a secret store or use a key management service through
  `IBlockFlowKeyProvider`. Losing it makes every encrypted property unreadable.
- **The anchor.** `FileSystemAnchor` writes checkpoints to `checkpoints/`, which anyone with access
  to the server can delete. Use `UseS3ObjectLockAnchor` from Semavex.BlockFlow.Anchors.S3.
- **What you encrypt.** `Payment.Reference` is free text, so it's encrypted, but with the payment's
  key: erasing the payer doesn't erase it. Keep personal data in the entity you'd erase.

To stop PostgreSQL and delete its data: `docker compose down -v`.
