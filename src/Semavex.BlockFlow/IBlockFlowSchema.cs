namespace Semavex.BlockFlow;

/// <summary>Creates and upgrades the database objects BlockFlow needs.</summary>
public interface IBlockFlowSchema
{
    /// <summary>
    /// Creates BlockFlow's schema and tables if they don't exist yet. It's safe to call on every
    /// startup, including from several application instances at the same time.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the schema is ready.</returns>
    /// <exception cref="InvalidOperationException">
    /// The database was set up by a newer version of BlockFlow than this one.
    /// </exception>
    Task EnsureCreatedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the SQL script that <see cref="EnsureCreatedAsync"/> runs, for teams that apply
    /// database changes themselves. The script can safely be run more than once.
    /// </summary>
    /// <returns>The SQL script.</returns>
    string GenerateScript();
}
