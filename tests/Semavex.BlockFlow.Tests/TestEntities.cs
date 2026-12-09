using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Semavex.BlockFlow.Tests;

public sealed class Payment
{
    public Guid Id { get; set; }

    [Indexed]
    public string AccountId { get; set; } = "";

    public decimal Amount { get; set; }

    [Encrypted]
    public string CardNumber { get; set; } = "";
}

public sealed class PaymentTransaction
{
    public long Id { get; set; }
}

public sealed class HTTPRequestLog
{
    public long Id { get; set; }
}

public sealed class Customer
{
    public string CustomerId { get; set; } = "";

    public string Name { get; set; } = "";
}

public sealed class Order
{
    [Key]
    public string OrderNumber { get; set; } = "";

    public long Id { get; set; }
}

public sealed class Invoice
{
    public long Id { get; set; }

    // Read-only and computed properties aren't stored.
    public string Display => $"Invoice {Id}";
}

public sealed class NoKey
{
    public string Name { get; set; } = "";
}

public sealed class TwoKeys
{
    [Key]
    public long First { get; set; }

    [Key]
    public long Second { get; set; }
}

public sealed class DecimalKey
{
    public decimal Id { get; set; }
}

public sealed class EncryptedKey
{
    [Encrypted]
    public Guid Id { get; set; }
}

public sealed class IndexedKey
{
    [Indexed]
    public Guid Id { get; set; }
}

public sealed class EncryptedAndIndexed
{
    public Guid Id { get; set; }

    [Encrypted]
    [Indexed]
    public string Secret { get; set; } = "";
}

public abstract class AbstractEntity
{
    public Guid Id { get; set; }
}

public sealed class Box<T>
{
    public Guid Id { get; set; }

    public T? Value { get; set; }
}

public sealed class Account
{
    public Guid Id { get; set; }

    [JsonPropertyName("holder")]
    public string HolderName { get; set; } = "";

    [Encrypted]
    public string Iban { get; set; } = "";

    [Encrypted]
    public DateOnly? BirthDate { get; set; }

    public int Balance { get; private set; }

    // Computed from an encrypted property: must never end up in the unencrypted attributes.
    public string Summary => $"{HolderName} {Iban}";

    [JsonIgnore]
    public string Scratch { get; set; } = "";

    public void Deposit(int amount) => Balance += amount;
}
