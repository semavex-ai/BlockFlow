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
