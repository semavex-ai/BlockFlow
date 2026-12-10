using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Semavex.BlockFlow.Anchors.S3.Tests;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(S3Fixture))]
[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Semavex.BlockFlow.Anchors.S3.Tests;

/// <summary>
/// An S3-compatible server with versioning and Object Lock (Versity S3 Gateway) in Docker, shared by
/// every test. Each test uses its own bucket.
/// </summary>
public sealed class S3Fixture : IAsyncLifetime
{
    public const string Image = "versity/versitygw:v1.12.0";

    private const int Port = 7070;
    private const string AccessKey = "blockflow-test";
    private const string SecretKey = "blockflow-test-secret";

    private readonly IContainer _container = new ContainerBuilder(Image)
        .WithPortBinding(Port, assignRandomHostPort: true)
        .WithEnvironment("ROOT_ACCESS_KEY", AccessKey)
        .WithEnvironment("ROOT_SECRET_KEY", SecretKey)
        .WithTmpfsMount("/data")
        .WithTmpfsMount("/versions")
        .WithTmpfsMount("/meta")
        .WithCommand("posix", "--versioning-dir", "/versions", "--sidecar", "/meta", "/data")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("listening on"))
        .Build();

    private AmazonS3Client? _client;

    public IAmazonS3 Client => _client ?? throw new InvalidOperationException("The S3 server hasn't started.");

    /// <summary>Creates a bucket with Object Lock enabled, which also enables versioning.</summary>
    public async Task<string> CreateBucketAsync(CancellationToken cancellationToken)
    {
        var name = "bf-" + Guid.NewGuid().ToString("N")[..16];
        await Client.PutBucketAsync(new PutBucketRequest { BucketName = name, ObjectLockEnabledForBucket = true }, cancellationToken);
        return name;
    }

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);

        _client = new AmazonS3Client(
            new BasicAWSCredentials(AccessKey, SecretKey),
            new AmazonS3Config
            {
                ServiceURL = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(Port)}",
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
            });
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        await _container.DisposeAsync();
    }
}

/// <summary>PostgreSQL in Docker, for the end-to-end tests.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    public static string NewSchemaName() => "t_" + Guid.NewGuid().ToString("N")[..16];

    public async ValueTask InitializeAsync() => await _container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
