using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;

namespace Semavex.BlockFlow.Anchors.S3;

/// <summary>
/// Stores checkpoints in an S3 bucket with Object Lock, as one object per checkpoint at
/// <c>{prefix}{schema}/{checkpoint ID}.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each checkpoint is written once, with a retention date: until it passes, nobody can delete it or
/// change it. Someone with write access to the bucket can still upload a new version over it, but the
/// original version stays, and verification reads the original and reports the attempt.
/// </para>
/// <para>
/// The credentials need <c>s3:PutObject</c>, <c>s3:PutObjectRetention</c>,
/// <c>s3:ListBucketVersions</c> and <c>s3:GetObjectVersion</c> on the bucket. They should not be able
/// to bypass governance retention, and shouldn't belong to anyone who administers the database.
/// </para>
/// </remarks>
public sealed partial class S3ObjectLockAnchor : IBlockFlowAnchor
{
    private const string Extension = ".json";

    private readonly IAmazonS3 _client;
    private readonly string _bucketName;
    private readonly string _prefix;
    private readonly TimeSpan _retention;
    private readonly ObjectLockMode _mode;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the anchor.</summary>
    /// <param name="client">The S3 client. The anchor doesn't dispose it.</param>
    /// <param name="options">The bucket, prefix and retention.</param>
    /// <param name="timeProvider">The clock used for retention dates. Defaults to the system clock.</param>
    public S3ObjectLockAnchor(IAmazonS3 client, S3ObjectLockAnchorOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _client = client;
        _bucketName = options.BucketName;
        _prefix = options.Prefix;
        _retention = options.Retention;
        _mode = options.Mode == S3RetentionMode.Compliance ? ObjectLockMode.Compliance : ObjectLockMode.Governance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">A checkpoint with this ID already exists.</exception>
    public async Task PublishAsync(
        string schema,
        string checkpointId,
        ReadOnlyMemory<byte> document,
        CancellationToken cancellationToken = default)
    {
        var key = SchemaPrefix(schema) + ValidateId(checkpointId) + Extension;

        using var content = new MemoryStream(document.ToArray(), writable: false);
        var request = new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = key,
            InputStream = content,
            ContentType = "application/json",
            ObjectLockMode = _mode,
            ObjectLockRetainUntilDate = (_timeProvider.GetUtcNow() + _retention).UtcDateTime,
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256,

            // Refuse to write if the key exists: a checkpoint is never replaced.
            IfNoneMatch = "*",
        };

        try
        {
            await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new InvalidOperationException(
                $"Checkpoint '{checkpointId}' already exists in bucket '{_bucketName}'; checkpoints are never replaced.",
                exception);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Returns each checkpoint's original version, and marks it as modified if the bucket holds later
    /// versions of it or a deletion marker.
    /// </remarks>
    public async IAsyncEnumerable<AnchoredDocument> ReadAllAsync(
        string schema,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prefix = SchemaPrefix(schema);

        // S3 lists each key's versions together, newest first; delete markers count as versions.
        var versionsByKey = new Dictionary<string, List<S3ObjectVersion>>(StringComparer.Ordinal);
        var request = new ListVersionsRequest { BucketName = _bucketName, Prefix = prefix };
        ListVersionsResponse response;
        do
        {
            response = await _client.ListVersionsAsync(request, cancellationToken).ConfigureAwait(false);
            foreach (var version in response.Versions ?? [])
            {
                if (!versionsByKey.TryGetValue(version.Key, out var versions))
                {
                    versions = [];
                    versionsByKey.Add(version.Key, versions);
                }

                versions.Add(version);
            }

            request.KeyMarker = response.NextKeyMarker;
            request.VersionIdMarker = response.NextVersionIdMarker;
        }
        while (response.IsTruncated == true);

        foreach (var (key, versions) in versionsByKey.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var name = key[prefix.Length..];
            if (!name.EndsWith(Extension, StringComparison.Ordinal) || name.Contains('/', StringComparison.Ordinal))
            {
                continue; // not a checkpoint
            }

            var original = versions.LastOrDefault(version => version.IsDeleteMarker != true);
            if (original is null)
            {
                continue; // only deletion markers: nothing left to read
            }

            using var objectResponse = await _client.GetObjectAsync(
                new GetObjectRequest { BucketName = _bucketName, Key = key, VersionId = original.VersionId },
                cancellationToken).ConfigureAwait(false);

            using var buffer = new MemoryStream();
            await objectResponse.ResponseStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

            yield return new AnchoredDocument(name[..^Extension.Length], buffer.ToArray(), wasModified: versions.Count > 1);
        }
    }

    private string SchemaPrefix(string schema)
    {
        ArgumentException.ThrowIfNullOrEmpty(schema);
        if (!SchemaPattern().IsMatch(schema))
        {
            throw new ArgumentException($"'{schema}' isn't a valid BlockFlow schema name.", nameof(schema));
        }

        return _prefix + schema + "/";
    }

    private static string ValidateId(string checkpointId) =>
        checkpointId is not null && IdPattern().IsMatch(checkpointId)
            ? checkpointId
            : throw new ArgumentException($"'{checkpointId}' isn't a valid checkpoint ID.", nameof(checkpointId));

    [GeneratedRegex(@"^[a-z_][a-z0-9_]{0,39}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SchemaPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
