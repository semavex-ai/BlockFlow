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
