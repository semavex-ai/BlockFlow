namespace Semavex.BlockFlow.Anchors.S3;

/// <summary>Where and how <see cref="S3ObjectLockAnchor"/> stores checkpoints.</summary>
public sealed class S3ObjectLockAnchorOptions
{
    /// <summary>
    /// The bucket. It must have been created with Object Lock enabled, which also turns on versioning.
    /// </summary>
    public string BucketName { get; set; } = "";

    /// <summary>
    /// The key prefix checkpoints are stored under, followed by the schema name. Default:
    /// <c>blockflow/</c>. Use an empty string to store them at the bucket's root.
    /// </summary>
    public string Prefix { get; set; } = "blockflow/";

    /// <summary>
    /// How long each checkpoint is protected from changes and deletion. Required. Choose at least as
    /// long as you need to be able to prove the history, such as your audit retention period: in
    /// compliance mode nobody, including the account's root user, can shorten it.
    /// </summary>
    public TimeSpan Retention { get; set; }

    /// <summary>
    /// The Object Lock retention mode. Default: <see cref="S3RetentionMode.Compliance"/>.
    /// </summary>
    public S3RetentionMode Mode { get; set; } = S3RetentionMode.Compliance;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(BucketName))
        {
            throw new ArgumentException("Set the bucket name.", nameof(BucketName));
        }

        if (Retention <= TimeSpan.Zero)
        {
            throw new ArgumentException("Set how long checkpoints are retained; there's no default.", nameof(Retention));
        }

        if (Prefix is null || (Prefix.Length > 0 && !Prefix.EndsWith('/')))
        {
            throw new ArgumentException("The prefix must be empty or end with '/'.", nameof(Prefix));
        }

        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentException($"Unknown retention mode {Mode}.", nameof(Mode));
        }
    }
}

/// <summary>S3 Object Lock retention modes.</summary>
public enum S3RetentionMode
{
    /// <summary>
    /// Nobody can change or delete a checkpoint, or shorten its retention, until it expires: not even
    /// the account's root user. Use this for evidence that must hold up against insiders.
    /// </summary>
    Compliance,

    /// <summary>
    /// Users with the <c>s3:BypassGovernanceRetention</c> permission can still change or delete
    /// checkpoints. Weaker; suitable for trying the anchor out.
    /// </summary>
    Governance,
}
