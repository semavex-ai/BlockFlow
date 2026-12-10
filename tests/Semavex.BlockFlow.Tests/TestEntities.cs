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

public enum ShipmentStatus
{
    Created = 1,
    Shipped = 2,
}

public sealed class Shipment
{
    public long Id { get; set; }

    [Version]
    public int Version { get; set; }

    public string Sender { get; set; } = "";

    public string? Note { get; set; }

    public char Grade { get; set; }

    public int Items { get; set; }

    public long? Weight { get; set; }

    public decimal Value { get; set; }

    public float Ratio { get; set; }

    public bool Fragile { get; set; }

    public bool? Insured { get; set; }

    public ShipmentStatus Status { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<ShipmentStatus>))]
    public ShipmentStatus Stage { get; set; }

    public DateTimeOffset SentAt { get; set; }

    public DateTime? DeliveredAt { get; set; }

    public DateOnly Day { get; set; }

    public Guid CourierId { get; set; }

    public byte[] Label { get; set; } = [];

    [JsonConverter(typeof(UpperCaseConverter))]
    public string Code { get; set; } = "";

    [Encrypted]
    public string Recipient { get; set; } = "";

    public string Display => $"Shipment {Id}";
}

public sealed class UpperCaseConverter : JsonConverter<string>
{
    public override string? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        reader.GetString()?.ToLowerInvariant();

    public override void Write(System.Text.Json.Utf8JsonWriter writer, string value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUpperInvariant());
}

public sealed class TwoVersions
{
    public Guid Id { get; set; }

    [Version]
    public int First { get; set; }

    [Version]
    public int Second { get; set; }
}

public sealed class LongVersion
{
    public Guid Id { get; set; }

    [Version]
    public long Version { get; set; }
}

public sealed class ReadOnlyVersion
{
    public Guid Id { get; set; }

    [Version]
    public int Version { get; }
}

public sealed class IndexedVersion
{
    public Guid Id { get; set; }

    [Version]
    [Indexed]
    public int Version { get; set; }
}

public sealed class IndexedBytes
{
    public Guid Id { get; set; }

    [Indexed]
    public byte[] Data { get; set; } = [];
}
