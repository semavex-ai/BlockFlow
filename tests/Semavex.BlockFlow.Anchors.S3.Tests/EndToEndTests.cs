using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Semavex.BlockFlow.Anchors.S3.Tests;

public sealed class Payment
{
    public Guid Id { get; set; }

    public decimal Amount { get; set; }

    [Encrypted]
    public string CardNumber { get; set; } = "";
}

/// <summary>BlockFlow with PostgreSQL and S3 checkpoints together, as an application would run it.</summary>
public sealed class EndToEndTests(S3Fixture s3, PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] MasterKey = LocalKeyProvider.GenerateKey();

    private async Task<ServiceProvider> StartAsync(string schema, string bucket)
    {
        var services = new ServiceCollection()
            .AddBlockFlow(blockFlow => blockFlow
                .UsePostgreSql(postgres.ConnectionString)
                .UseSchema(schema)
                .UseKeyProvider(new LocalKeyProvider("2026-12", MasterKey))
                .UseS3ObjectLockAnchor(s3.Client, anchor =>
                {
                    anchor.BucketName = bucket;
                    anchor.Retention = TimeSpan.FromDays(1);
                })
                .AddEntity<Payment>())
            .BuildServiceProvider();

        await services.EnsureBlockFlowSchemaAsync(Ct);
        return services;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var dataSource = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task Removing_the_newest_entries_is_caught_by_the_S3_checkpoint()
    {
        var schema = PostgresFixture.NewSchemaName();
        var bucket = await s3.CreateBucketAsync(Ct);
        await using var services = await StartAsync(schema, bucket);
        var store = services.GetRequiredService<IBlockFlowStore>();
        var auditor = services.GetRequiredService<IBlockFlowAuditor>();

        var payments = Enumerable.Range(1, 3).Select(i => new Payment { Id = Guid.NewGuid(), Amount = i, CardNumber = "4111" }).ToList();
        foreach (var payment in payments)
        {
            await store.InsertAsync(payment, Ct);
        }

        await auditor.CreateCheckpointAsync(Ct);

        var clean = await auditor.VerifyAsync(cancellationToken: Ct);
        Assert.True(clean.IsValid);
        Assert.Equal(1, clean.CheckpointsVerified);

        // A database administrator removes the last payment and every trace of it. The rest of the
        // database is consistent again, so only the checkpoint in S3 shows what happened.
        var last = payments[^1].Id;
        await ExecuteAsync(
            $"ALTER TABLE \"{schema}\".payment_ledger DISABLE TRIGGER USER; " +
            $"DELETE FROM \"{schema}\".payment_ledger WHERE seq = 3; " +
            $"ALTER TABLE \"{schema}\".payment_ledger ENABLE TRIGGER USER; " +
            $"DELETE FROM \"{schema}\".payment WHERE entity_key = '{last}'; " +
            $"DELETE FROM \"{schema}\".payment_keys WHERE entity_key = '{last}';");

        var report = await auditor.VerifyAsync(cancellationToken: Ct);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(FindingKind.LedgerTruncated, finding.Kind);
        Assert.Equal(3, finding.Sequence);
    }

    [Fact]
    public async Task A_forged_checkpoint_version_is_reported_and_the_original_is_still_used()
    {
        var schema = PostgresFixture.NewSchemaName();
        var bucket = await s3.CreateBucketAsync(Ct);
        await using var services = await StartAsync(schema, bucket);
        await services.GetRequiredService<IBlockFlowStore>().InsertAsync(new Payment { Id = Guid.NewGuid(), Amount = 1 }, Ct);
        var checkpoint = await services.GetRequiredService<IBlockFlowAuditor>().CreateCheckpointAsync(Ct);

        await s3.Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = $"blockflow/{schema}/{checkpoint.Id}.json",
            ContentBody = "{\"forged\":true}",
        }, Ct);

        var report = await services.GetRequiredService<IBlockFlowAuditor>().VerifyAsync(cancellationToken: Ct);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(FindingKind.CheckpointModified, finding.Kind);
        Assert.Equal(checkpoint.Id, finding.CheckpointId);
        Assert.Equal(1, report.CheckpointsVerified);
    }
}
