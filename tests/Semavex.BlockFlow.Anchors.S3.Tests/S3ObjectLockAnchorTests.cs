using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;

namespace Semavex.BlockFlow.Anchors.S3.Tests;

public sealed class S3ObjectLockAnchorTests(S3Fixture s3)
{
    private const string Schema = "blockflow";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Document = Encoding.UTF8.GetBytes("{\"checkpoint\":1}");

    private async Task<(S3ObjectLockAnchor Anchor, string Bucket)> NewAnchorAsync(string prefix = "blockflow/")
    {
        var bucket = await s3.CreateBucketAsync(Ct);
        var anchor = new S3ObjectLockAnchor(s3.Client, new S3ObjectLockAnchorOptions
        {
            BucketName = bucket,
            Prefix = prefix,
            Retention = TimeSpan.FromDays(1),
        });
        return (anchor, bucket);
    }

    private static async Task<List<AnchoredDocument>> ReadAllAsync(IBlockFlowAnchor anchor, string schema = Schema)
    {
        var documents = new List<AnchoredDocument>();
        await foreach (var document in anchor.ReadAllAsync(schema, Ct))
        {
            documents.Add(document);
        }

        return documents;
    }

    [Fact]
    public async Task Published_checkpoints_are_read_back()
    {
        var (anchor, bucket) = await NewAnchorAsync();

        await anchor.PublishAsync(Schema, "20261209T101112.345678Z-0a1b2c3d", Document, Ct);
        await anchor.PublishAsync(Schema, "20261209T111112.345678Z-0a1b2c3d", Document, Ct);

        var documents = await ReadAllAsync(anchor);
        Assert.Equal(
            ["20261209T101112.345678Z-0a1b2c3d", "20261209T111112.345678Z-0a1b2c3d"],
            documents.Select(document => document.CheckpointId));
        Assert.All(documents, document => Assert.Equal(Document, document.Content.ToArray()));
        Assert.All(documents, document => Assert.False(document.WasModified));

        // Stored where the documentation says.
        var head = await s3.Client.GetObjectMetadataAsync(bucket, "blockflow/blockflow/20261209T101112.345678Z-0a1b2c3d.json", Ct);
        Assert.Equal("application/json", head.Headers.ContentType);
    }

    [Fact]
    public async Task Checkpoints_are_locked_in_compliance_mode_for_the_retention_period()
    {
        var (anchor, bucket) = await NewAnchorAsync();
        const string Key = "blockflow/blockflow/20261209T101112.345678Z-0a1b2c3d.json";
        var before = DateTime.UtcNow;

        await anchor.PublishAsync(Schema, "20261209T101112.345678Z-0a1b2c3d", Document, Ct);

        var retention = (await s3.Client.GetObjectRetentionAsync(new GetObjectRetentionRequest { BucketName = bucket, Key = Key }, Ct)).Retention;
        Assert.Equal(ObjectLockRetentionMode.Compliance, retention.Mode);
        Assert.InRange(retention.RetainUntilDate!.Value.ToUniversalTime(), before.AddDays(1).AddMinutes(-1), DateTime.UtcNow.AddDays(1).AddMinutes(1));

        var versionId = (await s3.Client.GetObjectMetadataAsync(bucket, Key, Ct)).VersionId;
        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            s3.Client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = Key, VersionId = versionId }, Ct));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task An_existing_checkpoint_is_never_replaced()
    {
        var (anchor, _) = await NewAnchorAsync();
        await anchor.PublishAsync(Schema, "20261209T101112.345678Z-0a1b2c3d", Document, Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => anchor.PublishAsync(Schema, "20261209T101112.345678Z-0a1b2c3d", "{}"u8.ToArray(), Ct));

        Assert.Equal(Document, (await ReadAllAsync(anchor)).Single().Content.ToArray());
    }

    [Fact]
    public async Task An_overwritten_checkpoint_is_read_in_its_original_version_and_flagged()
    {
        var (anchor, bucket) = await NewAnchorAsync();
        await anchor.PublishAsync(Schema, "20261209T101112.345678Z-0a1b2c3d", Document, Ct);

        // Someone with write access uploads a forged version over it.
        await s3.Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "blockflow/blockflow/20261209T101112.345678Z-0a1b2c3d.json",
            ContentBody = "{\"forged\":true}",
        }, Ct);

        var document = Assert.Single(await ReadAllAsync(anchor));
        Assert.Equal(Document, document.Content.ToArray());
        Assert.True(document.WasModified);
    }

    [Fact]
    public async Task A_deleted_checkpoint_is_still_read_and_flagged()
    {
        var (anchor, bucket) = await NewAnchorAsync();
        await anchor.PublishAsync(Schema, "20261209T101112.345678Z-0a1b2c3d", Document, Ct);

        // Without a version ID, a delete only adds a deletion marker; the locked version stays.
        await s3.Client.DeleteObjectAsync(bucket, "blockflow/blockflow/20261209T101112.345678Z-0a1b2c3d.json", Ct);

        var document = Assert.Single(await ReadAllAsync(anchor));
        Assert.Equal(Document, document.Content.ToArray());
        Assert.True(document.WasModified);
    }

    [Fact]
    public async Task Schemas_and_other_objects_are_kept_apart()
    {
        var (anchor, bucket) = await NewAnchorAsync(prefix: "");
        await anchor.PublishAsync("audit", "20261209T101112.345678Z-0a1b2c3d", Document, Ct);
        await anchor.PublishAsync(Schema, "20261209T111112.345678Z-0a1b2c3d", Document, Ct);
        await s3.Client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = "blockflow/readme.txt", ContentBody = "x" }, Ct);
        await s3.Client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = "blockflow/nested/a.json", ContentBody = "{}" }, Ct);

        Assert.Equal("20261209T111112.345678Z-0a1b2c3d", Assert.Single(await ReadAllAsync(anchor)).CheckpointId);
        Assert.Equal("20261209T101112.345678Z-0a1b2c3d", Assert.Single(await ReadAllAsync(anchor, "audit")).CheckpointId);
    }

    [Fact]
    public async Task An_empty_or_unknown_schema_has_no_checkpoints()
    {
        var (anchor, _) = await NewAnchorAsync();

        Assert.Empty(await ReadAllAsync(anchor));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("")]
    public async Task Invalid_checkpoint_ids_are_rejected(string id)
    {
        var (anchor, _) = await NewAnchorAsync();

        await Assert.ThrowsAnyAsync<ArgumentException>(() => anchor.PublishAsync(Schema, id, Document, Ct));
    }

    [Fact]
    public void Options_are_validated()
    {
        S3ObjectLockAnchor Create(Action<S3ObjectLockAnchorOptions> configure)
        {
            var options = new S3ObjectLockAnchorOptions { BucketName = "bucket", Retention = TimeSpan.FromDays(1) };
            configure(options);
            return new S3ObjectLockAnchor(s3.Client, options);
        }

        Assert.NotNull(Create(_ => { }));
        Assert.Throws<ArgumentException>(() => Create(options => options.BucketName = ""));
        Assert.Throws<ArgumentException>(() => Create(options => options.Retention = TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => Create(options => options.Prefix = "no-slash"));
        Assert.Throws<ArgumentException>(() => Create(options => options.Mode = (S3RetentionMode)42));
    }
}
