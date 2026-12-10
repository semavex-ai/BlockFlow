namespace Semavex.BlockFlow.PostgreSql.Tests;

public sealed class Patient
{
    public Guid Id { get; set; }

    [Indexed]
    public string Clinic { get; set; } = "";

    public int Visits { get; set; }

    [Encrypted]
    public string Name { get; set; } = "";

    [Encrypted]
    public string Diagnosis { get; set; } = "";
}

/// <summary>A long key, and a table name that's a reserved word in SQL.</summary>
public sealed class Order
{
    public long Id { get; set; }

    public decimal Total { get; set; }
}

/// <summary>A string key and no indexed properties.</summary>
public sealed class Document
{
    public string Id { get; set; } = "";

    [Encrypted]
    public string Body { get; set; } = "";
}

/// <summary>An indexed property whose index name exceeds PostgreSQL's 63-byte limit.</summary>
public sealed class LongIndexName
{
    public Guid Id { get; set; }

    [Indexed]
    public string AVeryLongPropertyNameThatPushesTheIndexNamePastSixtyThreeBytes { get; set; } = "";
}

public enum ParcelStatus
{
    Created = 1,
    Shipped = 2,
    Delivered = 3,
}

/// <summary>Every kind of property a query can use, plus a version and an encrypted property.</summary>
public sealed class Parcel
{
    public Guid Id { get; set; }

    [Version]
    public int Version { get; set; }

    [Indexed]
    public string Sender { get; set; } = "";

    public string? Note { get; set; }

    // char's default, '\0', is a character PostgreSQL can't store in JSON.
    public char Grade { get; set; } = 'A';

    [Indexed]
    public int Items { get; set; }

    public long? Weight { get; set; }

    [Indexed]
    public decimal Value { get; set; }

    public double Ratio { get; set; }

    public bool Fragile { get; set; }

    public bool? Insured { get; set; }

    [Indexed]
    public ParcelStatus Status { get; set; }

    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
    public ParcelStatus Stage { get; set; }

    [Indexed]
    public DateTimeOffset SentAt { get; set; }

    public DateTime? DeliveredAt { get; set; }

    [Indexed]
    public DateOnly Day { get; set; }

    public TimeOnly Slot { get; set; }

    public Guid? CourierId { get; set; }

    [Encrypted]
    public string Recipient { get; set; } = "";
}

/// <summary>A later version of <see cref="Parcel"/> in the same table: Items became text, and fewer properties are indexed.</summary>
public sealed class ParcelRevised
{
    public Guid Id { get; set; }

    [Indexed]
    public string Sender { get; set; } = "";

    [Indexed]
    public string Items { get; set; } = "";
}
