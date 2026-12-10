using Amazon.S3;
using Microsoft.Extensions.DependencyInjection;
using Semavex.BlockFlow.Anchors.S3;

namespace Semavex.BlockFlow;

/// <summary>Configures BlockFlow to store checkpoints in S3 with Object Lock.</summary>
public static class BlockFlowS3AnchorBuilderExtensions
{
    /// <summary>Stores checkpoints in an S3 bucket with Object Lock, using the given client.</summary>
    /// <example>
    /// <code>
    /// blockFlow.UseS3ObjectLockAnchor(s3Client, anchor =>
    /// {
    ///     anchor.BucketName = "acme-blockflow-checkpoints";
    ///     anchor.Retention = TimeSpan.FromDays(7 * 365);
    /// });
    /// </code>
    /// </example>
    /// <param name="builder">The BlockFlow builder.</param>
    /// <param name="client">The S3 client. BlockFlow doesn't dispose it.</param>
    /// <param name="configure">Sets the bucket, prefix and retention.</param>
    /// <returns>The builder, for chaining.</returns>
    public static BlockFlowBuilder UseS3ObjectLockAnchor(
        this BlockFlowBuilder builder,
        IAmazonS3 client,
        Action<S3ObjectLockAnchorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(client);

        var options = Configure(configure);
        return builder.UseAnchor(services => new S3ObjectLockAnchor(client, options, services.GetService<TimeProvider>()));
    }

    /// <summary>
    /// Stores checkpoints in an S3 bucket with Object Lock, using the <see cref="IAmazonS3"/> client
    /// registered in the application's services (for example with AWSSDK.Extensions.NETCore.Setup).
    /// </summary>
    /// <param name="builder">The BlockFlow builder.</param>
    /// <param name="configure">Sets the bucket, prefix and retention.</param>
    /// <returns>The builder, for chaining.</returns>
    public static BlockFlowBuilder UseS3ObjectLockAnchor(
        this BlockFlowBuilder builder,
        Action<S3ObjectLockAnchorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = Configure(configure);
        return builder.UseAnchor(services => new S3ObjectLockAnchor(
            services.GetRequiredService<IAmazonS3>(),
            options,
            services.GetService<TimeProvider>()));
    }

    // Options are validated now, so mistakes fail at startup.
    private static S3ObjectLockAnchorOptions Configure(Action<S3ObjectLockAnchorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new S3ObjectLockAnchorOptions();
        configure(options);
        options.Validate();
        return options;
    }
}
