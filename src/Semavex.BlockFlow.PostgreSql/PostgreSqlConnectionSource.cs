using Npgsql;

namespace Semavex.BlockFlow.PostgreSql;

/// <summary>
/// Holds the data source BlockFlow uses and remembers whether BlockFlow created it,
/// so a data source the application passed in is never disposed by BlockFlow.
/// Registered under this internal type so it can't clash with the application's own
/// <see cref="NpgsqlDataSource"/> registration.
/// </summary>
internal sealed class PostgreSqlConnectionSource(NpgsqlDataSource dataSource, bool ownsDataSource)
    : IAsyncDisposable, IDisposable
{
    public NpgsqlDataSource DataSource { get; } = dataSource;

    public void Dispose()
    {
        if (ownsDataSource)
        {
            DataSource.Dispose();
        }
    }

    public ValueTask DisposeAsync() => ownsDataSource ? DataSource.DisposeAsync() : ValueTask.CompletedTask;
}
