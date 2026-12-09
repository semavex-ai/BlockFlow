namespace Semavex.BlockFlow;

/// <summary>The kind of change a ledger entry records.</summary>
public enum ChangeKind
{
    /// <summary>The entity was created.</summary>
    Insert = 1,

    /// <summary>The entity was changed.</summary>
    Update = 2,

    /// <summary>The entity was deleted. Its history stays readable.</summary>
    Delete = 3,

    /// <summary>
    /// The entity's data key was destroyed, so none of its stored versions can be decrypted again.
    /// </summary>
    Erase = 4,
}
