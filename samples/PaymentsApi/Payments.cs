using Semavex.BlockFlow;

namespace PaymentsApi;

/// <summary>
/// The person who pays. Personal data lives here, apart from the payments, so erasing a payer makes
/// their name and IBAN unreadable everywhere while the payments, and their history, stay intact.
/// </summary>
public sealed class Payer
{
    public Guid Id { get; set; }

    [Version]
    public int Version { get; set; }

    [Encrypted]
    public string Name { get; set; } = "";

    [Encrypted]
    public string Iban { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
}

public enum PaymentStatus
{
    Pending = 1,
    Settled = 2,
    Refunded = 3,
}

/// <summary>A payment into one of the application's accounts. Every change is kept in the ledger.</summary>
public sealed class Payment
{
    public Guid Id { get; set; }

    // Set by BlockFlow on every read and write. Sent to clients as the ETag.
    [Version]
    public int Version { get; set; }

    [Indexed]
    public string AccountId { get; set; } = "";

    [Indexed]
    public Guid PayerId { get; set; }

    public decimal Amount { get; set; }

    public string Currency { get; set; } = "";

    [Indexed]
    public PaymentStatus Status { get; set; }

    // Free text that might hold personal data, so it's encrypted. It's encrypted with the payment's
    // own key: erasing the payer doesn't erase it, erasing the payment does.
    [Encrypted]
    public string? Reference { get; set; }

    [Indexed]
    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? SettledAt { get; set; }

    public DateTimeOffset? RefundedAt { get; set; }
}

public sealed record CreatePayer(string Name, string Iban);

public sealed record CreatePayment(string AccountId, Guid PayerId, decimal Amount, string Currency, string? Reference);
