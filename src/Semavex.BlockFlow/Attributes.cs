namespace Semavex.BlockFlow;

/// <summary>
/// Stores the property encrypted with AES-256-GCM. Encrypted properties can't be indexed
/// or used in query filters.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class EncryptedAttribute : Attribute
{
}

/// <summary>
/// Creates a database index on the property so queries can filter on it efficiently.
/// Only unencrypted properties can be indexed.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class IndexedAttribute : Attribute
{
}

/// <summary>
/// Marks an <see cref="int"/> property that holds the entity's version, for optimistic concurrency.
/// BlockFlow sets it whenever it reads or writes the entity, and an update fails with
/// <see cref="ConcurrencyConflictException"/> if the entity was changed since that version.
/// </summary>
/// <remarks>
/// The property isn't stored with the entity's data: the version is recorded in the ledger.
/// </remarks>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class VersionAttribute : Attribute
{
}
