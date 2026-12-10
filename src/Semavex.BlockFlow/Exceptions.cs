namespace Semavex.BlockFlow;

/// <summary>The base type for errors BlockFlow reports about stored data.</summary>
public class BlockFlowException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public BlockFlowException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="innerException">The underlying error.</param>
    public BlockFlowException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Base type for errors about one specific entity.</summary>
public abstract class EntityException : BlockFlowException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="entityType">The entity type.</param>
    /// <param name="key">The entity's key.</param>
    /// <param name="message">What went wrong.</param>
    protected EntityException(Type entityType, object key, string message)
        : base(message)
    {
        EntityType = entityType;
        Key = key;
    }

    /// <summary>The entity type.</summary>
    public Type EntityType { get; }

    /// <summary>The entity's key.</summary>
    public object Key { get; }
}

/// <summary>No entity with the given key exists.</summary>
public sealed class EntityNotFoundException : EntityException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="entityType">The entity type.</param>
    /// <param name="key">The key that wasn't found.</param>
    public EntityNotFoundException(Type entityType, object key)
        : base(entityType, key, $"No {entityType.Name} with key '{key}' exists.")
    {
    }
}

/// <summary>An entity with the given key already exists.</summary>
public sealed class EntityAlreadyExistsException : EntityException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="entityType">The entity type.</param>
    /// <param name="key">The duplicate key.</param>
    public EntityAlreadyExistsException(Type entityType, object key)
        : base(entityType, key, $"A {entityType.Name} with key '{key}' already exists.")
    {
    }
}

/// <summary>The entity was erased, so it can't be changed, read or reused.</summary>
public sealed class EntityErasedException : EntityException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="entityType">The entity type.</param>
    /// <param name="key">The erased entity's key.</param>
    public EntityErasedException(Type entityType, object key)
        : base(entityType, key, $"The {entityType.Name} with key '{key}' was erased. Erased keys can't be changed or reused.")
    {
    }
}

/// <summary>
/// The entity was changed after the version the caller read, so the caller's change would overwrite
/// someone else's. Read the entity again and retry, or report the conflict.
/// </summary>
public sealed class ConcurrencyConflictException : EntityException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="entityType">The entity type.</param>
    /// <param name="key">The entity's key.</param>
    /// <param name="expectedVersion">The version the caller read.</param>
    /// <param name="actualVersion">The entity's current version.</param>
    public ConcurrencyConflictException(Type entityType, object key, int expectedVersion, int actualVersion)
        : base(
            entityType,
            key,
            $"The {entityType.Name} with key '{key}' was changed by someone else: it's at version {actualVersion}, not {expectedVersion}.")
    {
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }

    /// <summary>The version the caller read.</summary>
    public int ExpectedVersion { get; }

    /// <summary>The entity's current version.</summary>
    public int ActualVersion { get; }
}

/// <summary>
/// Stored data failed authentication: it was modified outside BlockFlow, or the key used to read it
/// is wrong. Treat this as possible tampering.
/// </summary>
public sealed class DataIntegrityException : BlockFlowException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What failed.</param>
    /// <param name="innerException">The underlying error.</param>
    public DataIntegrityException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
