using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Querying;
using Semavex.BlockFlow.Serialization;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.PostgreSql.Tests;

/// <summary>Queries over real data: each kind of property, C# null semantics, sorting and paging.</summary>
public sealed class QueryTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] MasterKey = LocalKeyProvider.GenerateKey();

    private static readonly Guid CourierOne = Guid.NewGuid();
    private static readonly Guid CourierTwo = Guid.NewGuid();

    private static readonly DateTimeOffset Noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // Wall-clock times in different offsets: as text they sort C, A, D, B; as instants C, A, B, D.
    private static Parcel[] NewParcels() =>
    [
        new()
        {
            Id = Guid.NewGuid(), Sender = "alice", Grade = 'A', Items = 1, Value = 10.50m, Ratio = 0.1, Fragile = true,
            Status = ParcelStatus.Created, Stage = ParcelStatus.Created, SentAt = Noon,
            Day = new DateOnly(2026, 3, 1), Slot = new TimeOnly(9, 0), CourierId = CourierOne, Recipient = "Ann",
        },
        new()
        {
            Id = Guid.NewGuid(), Sender = "bob", Note = "leave at door", Grade = 'B', Items = 2, Weight = 500, Value = 99.99m,
            Ratio = 0.25, Insured = true, Status = ParcelStatus.Shipped, Stage = ParcelStatus.Shipped,
            SentAt = new DateTimeOffset(2026, 3, 1, 18, 0, 0, TimeSpan.FromHours(5)),
            Day = new DateOnly(2026, 3, 2), Slot = new TimeOnly(13, 30), CourierId = CourierTwo, Recipient = "Ben",
        },
        new()
        {
            Id = Guid.NewGuid(), Sender = "alice", Note = "fragile", Grade = 'C', Items = 3, Weight = 1500, Value = 1000m,
            Ratio = 1.5, Insured = false, Status = ParcelStatus.Delivered, Stage = ParcelStatus.Delivered,
            SentAt = new DateTimeOffset(2026, 3, 1, 3, 0, 0, TimeSpan.FromHours(-8)),
            DeliveredAt = new DateTime(2026, 3, 3, 8, 0, 0, DateTimeKind.Unspecified),
            Day = new DateOnly(2026, 2, 28), Slot = new TimeOnly(7, 15), CourierId = CourierOne, Recipient = "Cat",
        },
        new()
        {
            Id = Guid.NewGuid(), Sender = "dave", Grade = 'D', Items = 10, Weight = 20, Value = 0.01m, Ratio = -2, Fragile = true,
            Status = ParcelStatus.Shipped, Stage = ParcelStatus.Shipped, SentAt = Noon.AddHours(2),
            DeliveredAt = new DateTime(2026, 3, 2, 23, 0, 0, DateTimeKind.Utc),
            Day = new DateOnly(2026, 12, 31), Slot = new TimeOnly(23, 59, 59, 500), Recipient = "Dan",
        },
    ];

    private sealed record Seeded(ServiceProvider Services, string Schema, IBlockFlowStore Store, Parcel A, Parcel B, Parcel C, Parcel D)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    private async Task<Seeded> SeedAsync()
    {
        var schema = PostgresFixture.NewSchemaName();
        var services = postgres.CreateServices(schema, blockFlow => blockFlow
            .UseKeyProvider(new LocalKeyProvider("test-1", MasterKey))
            .AddEntity<Parcel>()
            .AddEntity<Order>());
        await services.EnsureBlockFlowSchemaAsync(Ct);

        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcels = NewParcels();
        foreach (var parcel in parcels)
        {
            await store.InsertAsync(parcel, Ct);
        }

        return new Seeded(services, schema, store, parcels[0], parcels[1], parcels[2], parcels[3]);
    }

    private static async Task<string> MatchesAsync(Seeded seeded, Expression<Func<Parcel, bool>> predicate)
    {
        var names = new Dictionary<Guid, string>
        {
            [seeded.A.Id] = "A", [seeded.B.Id] = "B", [seeded.C.Id] = "C", [seeded.D.Id] = "D",
        };
        var matches = await seeded.Store.Query<Parcel>().Where(predicate).ToListAsync(Ct);
        return string.Concat(matches.Select(parcel => names[parcel.Id]).Order(StringComparer.Ordinal));
    }

    private static async Task<string> OrderAsync(Seeded seeded, IBlockFlowQuery<Parcel> query)
    {
        var names = new Dictionary<Guid, string>
        {
            [seeded.A.Id] = "A", [seeded.B.Id] = "B", [seeded.C.Id] = "C", [seeded.D.Id] = "D",
        };
        return string.Concat((await query.ToListAsync(Ct)).Select(parcel => names[parcel.Id]));
    }

    [Fact]
    public async Task Text_values_are_compared_exactly()
    {
        await using var seeded = await SeedAsync();
        var courier = CourierOne;

        Assert.Equal("AC", await MatchesAsync(seeded, p => p.Sender == "alice"));
        Assert.Equal("", await MatchesAsync(seeded, p => p.Sender == "Alice"));
        Assert.Equal("B", await MatchesAsync(seeded, p => p.Grade == 'B'));
        Assert.Equal("AC", await MatchesAsync(seeded, p => p.CourierId == courier));
        Assert.Equal("BD", await MatchesAsync(seeded, p => p.Stage == ParcelStatus.Shipped));
        Assert.Equal("B", await MatchesAsync(seeded, p => p.Id == seeded.B.Id));
    }

    [Fact]
    public async Task Numbers_compare_as_numbers_not_as_text()
    {
        await using var seeded = await SeedAsync();

        Assert.Equal("CD", await MatchesAsync(seeded, p => p.Items > 2));
        Assert.Equal("BC", await MatchesAsync(seeded, p => p.Value >= 99.99m));
        Assert.Equal("AD", await MatchesAsync(seeded, p => p.Ratio < 0.2));
        Assert.Equal("BCD", await MatchesAsync(seeded, p => p.Status >= ParcelStatus.Shipped));
        Assert.Equal("A", await MatchesAsync(seeded, p => p.Value == 10.5m));
        Assert.Equal("ABCD", await MatchesAsync(seeded, p => p.Version == 1));
    }

    [Fact]
    public async Task Booleans_and_nullable_booleans_follow_csharp()
    {
        await using var seeded = await SeedAsync();

        Assert.Equal("AD", await MatchesAsync(seeded, p => p.Fragile));
        Assert.Equal("BC", await MatchesAsync(seeded, p => !p.Fragile));
        Assert.Equal("B", await MatchesAsync(seeded, p => p.Insured == true));
        Assert.Equal("C", await MatchesAsync(seeded, p => p.Insured == false));
        Assert.Equal("ACD", await MatchesAsync(seeded, p => p.Insured != true));
        Assert.Equal("ACD", await MatchesAsync(seeded, p => !(p.Insured == true)));
        Assert.Equal("AD", await MatchesAsync(seeded, p => p.Insured == null));
    }

    [Fact]
    public async Task Times_with_offsets_compare_as_instants()
    {
        await using var seeded = await SeedAsync();
        var noon = Noon;

        Assert.Equal("BD", await MatchesAsync(seeded, p => p.SentAt > noon));
        Assert.Equal("A", await MatchesAsync(seeded, p => p.SentAt == noon.ToOffset(TimeSpan.FromHours(-3))));
        Assert.Equal("CABD", await OrderAsync(seeded, seeded.Store.Query<Parcel>().OrderBy(p => p.SentAt)));
    }

    [Fact]
    public async Task Times_from_the_clock_find_themselves_despite_their_extra_precision()
    {
        await using var seeded = await SeedAsync();

        // .NET keeps 100-nanosecond ticks; PostgreSQL would round the 7th digit, the parameter would be cut.
        var precise = Noon.AddTicks(1_234_567).ToOffset(TimeSpan.FromHours(2));
        seeded.A.SentAt = precise;
        seeded.A.DeliveredAt = precise.UtcDateTime;
        await seeded.Store.UpdateAsync(seeded.A, Ct);

        Assert.Equal("A", await MatchesAsync(seeded, p => p.SentAt == precise));
        Assert.Equal("A", await MatchesAsync(seeded, p => p.DeliveredAt == precise.UtcDateTime));
        Assert.Equal("ABD", await MatchesAsync(seeded, p => p.SentAt >= precise));
        Assert.Equal(precise, (await seeded.Store.FindAsync<Parcel>(seeded.A.Id, Ct))!.SentAt);
    }

    [Fact]
    public async Task Dates_without_a_time_zone_are_read_as_utc()
    {
        await using var seeded = await SeedAsync();

        Assert.Equal("C", await MatchesAsync(seeded, p => p.DeliveredAt > new DateTime(2026, 3, 3, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("C", await MatchesAsync(seeded, p => p.DeliveredAt == new DateTime(2026, 3, 3, 8, 0, 0)));
        Assert.Equal("CD", await MatchesAsync(seeded, p => p.DeliveredAt >= new DateTimeOffset(2026, 3, 3, 0, 0, 0, TimeSpan.FromHours(1)).UtcDateTime));
        Assert.Equal("AB", await MatchesAsync(seeded, p => p.DeliveredAt == null));
    }

    [Fact]
    public async Task Dates_and_times_of_day_sort_chronologically()
    {
        await using var seeded = await SeedAsync();

        Assert.Equal("ABD", await MatchesAsync(seeded, p => p.Day >= new DateOnly(2026, 3, 1)));
        Assert.Equal("D", await MatchesAsync(seeded, p => p.Slot > new TimeOnly(13, 30)));
        Assert.Equal("CABD", await OrderAsync(seeded, seeded.Store.Query<Parcel>().OrderBy(p => p.Day)));
        Assert.Equal("CABD", await OrderAsync(seeded, seeded.Store.Query<Parcel>().OrderBy(p => p.Slot)));
    }

    [Fact]
    public async Task Null_semantics_follow_csharp()
    {
        await using var seeded = await SeedAsync();
        long? none = null;

        Assert.Equal("AD", await MatchesAsync(seeded, p => p.Note == null));
        Assert.Equal("BC", await MatchesAsync(seeded, p => p.Note != null));
        Assert.Equal("ABD", await MatchesAsync(seeded, p => p.Note != "fragile"));
        Assert.Equal("BC", await MatchesAsync(seeded, p => p.Weight > 100));
        Assert.Equal("AD", await MatchesAsync(seeded, p => !(p.Weight > 100)));
        Assert.Equal("BCD", await MatchesAsync(seeded, p => p.Weight.HasValue));
        Assert.Equal("", await MatchesAsync(seeded, p => p.Weight > none));
        Assert.Equal("ABCD", await MatchesAsync(seeded, p => !(p.Weight > none)));
    }

    [Fact]
    public async Task Contains_matches_any_of_the_values()
    {
        await using var seeded = await SeedAsync();
        string[] senders = ["alice", "dave"];
        var items = new List<int> { 1, 10 };
        ParcelStatus[] statuses = [ParcelStatus.Created, ParcelStatus.Delivered];
        string?[] notes = ["leave at door", null];
        Guid?[] couriers = [CourierTwo, null];
        DateTimeOffset[] times = [Noon, Noon.AddHours(2).ToOffset(TimeSpan.FromHours(9))];

        Assert.Equal("ACD", await MatchesAsync(seeded, p => senders.Contains(p.Sender)));
        Assert.Equal("AD", await MatchesAsync(seeded, p => items.Contains(p.Items)));
        Assert.Equal("AC", await MatchesAsync(seeded, p => statuses.Contains(p.Status)));
        Assert.Equal("ABD", await MatchesAsync(seeded, p => notes.Contains(p.Note)));
        Assert.Equal("BD", await MatchesAsync(seeded, p => couriers.Contains(p.CourierId)));
        Assert.Equal("AD", await MatchesAsync(seeded, p => times.Contains(p.SentAt)));
        Assert.Equal("BC", await MatchesAsync(seeded, p => !senders.Contains(p.Sender) || p.Items == 3));
    }

    [Fact]
    public async Task Results_are_decrypted_and_have_their_version()
    {
        await using var seeded = await SeedAsync();
        seeded.B.Items = 4;
        await seeded.Store.UpdateAsync(seeded.B, Ct);

        var parcel = Assert.Single(await seeded.Store.Query<Parcel>().Where(p => p.Version > 1).ToListAsync(Ct));

        Assert.Equal(("Ben", 2, 4), (parcel.Recipient, parcel.Version, parcel.Items));
        Assert.Equal(seeded.B.SentAt, parcel.SentAt);
    }

    [Fact]
    public async Task Deleted_and_erased_entities_are_not_returned()
    {
        await using var seeded = await SeedAsync();
        await seeded.Store.DeleteAsync<Parcel>(seeded.A.Id, Ct);
        await seeded.Store.EraseAsync<Parcel>(seeded.C.Id, Ct);

        Assert.Equal("BD", await MatchesAsync(seeded, _ => true));
        Assert.Equal(2, await seeded.Store.Query<Parcel>().CountAsync(Ct));
    }

    [Fact]
    public async Task Sorting_uses_every_key_and_ties_are_broken_by_key()
    {
        await using var seeded = await SeedAsync();
        var store = seeded.Store;

        Assert.Equal("CABD", await OrderAsync(seeded, store.Query<Parcel>().OrderBy(p => p.Sender).ThenByDescending(p => p.Items)));
        Assert.Equal("DBCA", await OrderAsync(seeded, store.Query<Parcel>().OrderBy(p => p.Weight)));
        Assert.Equal("ACBD", await OrderAsync(seeded, store.Query<Parcel>().OrderByDescending(p => p.Weight)));

        // OrderBy replaces an earlier sort order.
        Assert.Equal("ABCD", await OrderAsync(seeded, store.Query<Parcel>().OrderBy(p => p.Weight).OrderBy(p => p.Items)));

        var byFragile = await store.Query<Parcel>().OrderBy(p => p.Fragile).ToListAsync(Ct);
        Assert.Equal(
            byFragile.OrderBy(p => p.Fragile).ThenBy(p => p.Id.ToString(), StringComparer.Ordinal).Select(p => p.Id),
            byFragile.Select(p => p.Id));
    }

    [Fact]
    public async Task Paging_follows_linq()
    {
        await using var seeded = await SeedAsync();
        var bySender = seeded.Store.Query<Parcel>().OrderBy(p => p.Sender).ThenBy(p => p.Items);

        Assert.Equal("ACBD", await OrderAsync(seeded, bySender));
        Assert.Equal("CB", await OrderAsync(seeded, bySender.Skip(1).Take(2)));
        Assert.Equal("BD", await OrderAsync(seeded, bySender.Skip(1).Skip(1)));
        Assert.Equal("CB", await OrderAsync(seeded, bySender.Take(3).Skip(1)));
        Assert.Equal("AC", await OrderAsync(seeded, bySender.Take(2).Take(5)));
        Assert.Equal("", await OrderAsync(seeded, bySender.Take(0)));
        Assert.Equal("", await OrderAsync(seeded, bySender.Skip(10)));

        Assert.Throws<InvalidOperationException>(() => bySender.Skip(1).Where(p => p.Fragile));
        Assert.Throws<InvalidOperationException>(() => bySender.Take(1).OrderBy(p => p.Items));
        Assert.Throws<ArgumentOutOfRangeException>(() => bySender.Take(-1));
    }

    [Fact]
    public async Task Pages_cover_every_entity_exactly_once()
    {
        await using var seeded = await SeedAsync();
        var byFragile = seeded.Store.Query<Parcel>().OrderBy(p => p.Fragile);

        var pages = new List<Parcel>();
        for (var skip = 0; skip < 4; skip += 2)
        {
            pages.AddRange(await byFragile.Skip(skip).Take(2).ToListAsync(Ct));
        }

        Assert.Equal(4, pages.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public async Task Count_any_and_first_run_on_the_database()
    {
        await using var seeded = await SeedAsync();
        var store = seeded.Store;

        Assert.Equal(4, await store.Query<Parcel>().CountAsync(Ct));
        Assert.Equal(2, await store.Query<Parcel>().Where(p => p.Sender == "alice").CountAsync(Ct));
        Assert.Equal(1, await store.Query<Parcel>().Skip(3).CountAsync(Ct));
        Assert.Equal(2, await store.Query<Parcel>().Take(2).CountAsync(Ct));
        Assert.Equal(0, await store.Query<Parcel>().Take(0).CountAsync(Ct));

        Assert.True(await store.Query<Parcel>().Where(p => p.Items == 10).AnyAsync(Ct));
        Assert.False(await store.Query<Parcel>().Where(p => p.Sender == "nobody").AnyAsync(Ct));
        Assert.False(await store.Query<Parcel>().Skip(4).AnyAsync(Ct));

        Assert.Equal(seeded.C.Id, (await store.Query<Parcel>().OrderByDescending(p => p.Value).FirstOrDefaultAsync(Ct))?.Id);
        Assert.Null(await store.Query<Parcel>().Where(p => p.Items > 100).FirstOrDefaultAsync(Ct));
        Assert.Null(await store.Query<Parcel>().Skip(4).FirstOrDefaultAsync(Ct));
    }

    [Fact]
    public async Task Numeric_keys_can_be_filtered_and_sorted()
    {
        await using var seeded = await SeedAsync();
        foreach (var id in new long[] { 2, 10, 1 })
        {
            await seeded.Store.InsertAsync(new Order { Id = id, Total = id * 1.5m }, Ct);
        }

        var orders = await seeded.Store.Query<Order>().Where(o => o.Id > 1).OrderByDescending(o => o.Id).ToListAsync(Ct);

        Assert.Equal([10L, 2L], orders.Select(o => o.Id));
    }

    [Fact]
    public async Task Queries_on_indexed_properties_can_use_their_index()
    {
        await using var seeded = await SeedAsync();
        var noon = Noon;

        Assert.Matches("parcel_ix_Sender_", await PlanAsync(seeded, p => p.Sender == "alice"));
        Assert.Matches("parcel_ix_Items_", await PlanAsync(seeded, p => p.Items > 2));
        Assert.Matches("parcel_ix_Value_", await PlanAsync(seeded, p => p.Value <= 10m));
        Assert.Matches("parcel_ix_Status_", await PlanAsync(seeded, p => p.Status == ParcelStatus.Shipped));
        Assert.Matches("parcel_ix_SentAt_", await PlanAsync(seeded, p => p.SentAt > noon));
        Assert.Matches("parcel_ix_Day_", await PlanAsync(seeded, p => p.Day < new DateOnly(2026, 3, 1)));
    }

    /// <summary>The plan PostgreSQL picks for a query, with sequential scans discouraged as they'd win on a tiny table.</summary>
    private async Task<string> PlanAsync(Seeded seeded, Expression<Func<Parcel, bool>> predicate)
    {
        var model = seeded.Services.GetRequiredService<BlockFlowModel>();
        var entity = model.GetEntity(typeof(Parcel));
        var filter = new QueryTranslator(entity, seeded.Services.GetRequiredService<EntitySerializer>()).TranslateFilter(predicate);

        await using var dataSource = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        await using (var disable = new NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await disable.ExecuteNonQueryAsync(Ct);
        }

        await using var command = PostgreSqlQuerySql.Select(new NpgsqlCommand { Connection = connection }, seeded.Schema, entity, new QuerySpec(filter, [], 0, null));
        command.CommandText = "EXPLAIN " + command.CommandText;

        var plan = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            plan.Add(reader.GetString(0));
        }

        return string.Join("\n", plan);
    }

    [Fact]
    public async Task Indexes_follow_the_model_when_properties_change()
    {
        await using var seeded = await SeedAsync();

        // The same table, now with Items as text and fewer properties indexed.
        await using var revised = postgres.CreateServices(seeded.Schema, blockFlow => blockFlow
            .UseKeyProvider(new LocalKeyProvider("test-1", MasterKey))
            .AddEntity<ParcelRevised>(entity => entity.ToTable("parcel")));
        await revised.EnsureBlockFlowSchemaAsync(Ct);

        var indexes = await postgres.QueryAsync(
            $"SELECT indexname FROM pg_indexes WHERE schemaname = '{seeded.Schema}' AND tablename = 'parcel' AND indexname LIKE 'parcel\\_ix\\_%' ORDER BY indexname",
            reader => reader.GetString(0),
            Ct);

        Assert.Collection(
            indexes,
            name => Assert.Matches(new Regex("^parcel_ix_Items_[0-9a-f]{8}$"), name),
            name => Assert.Matches(new Regex("^parcel_ix_Sender_[0-9a-f]{8}$"), name));

        // The old numeric index on Items would reject this row.
        var store = revised.GetRequiredService<IBlockFlowStore>();
        var parcel = new ParcelRevised { Id = Guid.NewGuid(), Sender = "erin", Items = "many" };
        await store.InsertAsync(parcel, Ct);

        Assert.Equal(parcel.Id, (await store.Query<ParcelRevised>().Where(p => p.Items == "many").FirstOrDefaultAsync(Ct))?.Id);
    }
}
