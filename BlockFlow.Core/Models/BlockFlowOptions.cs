using System.Data;

namespace BlockFlow.Core.Models
{
    public class BlockFlowOptions
    {
        /// <summary>
        /// Database default schema. Default is "blk".
        /// </summary>
        public string DefaultSchema { get; init; } = "blk";

        /// <summary>
        /// Database connection string.
        /// </summary>
        public required string ConnectionString { get; init; }

        /// <summary>
        /// Gets or sets the encryption key used for encrypting sensitive data.
        /// </summary>
        public required string EncryptionKey { get; init; }

        /// <summary>
        /// Gets or sets the initialization vector (IV) used for encryption.
        /// </summary>
        public required string EncryptionIV { get; init; }

        /// <summary>
        /// Specifies the isolation level for database transactions. Default is ReadUncommitted.
        /// </summary>
        public IsolationLevel TransactionIsolationLevel { get; init; } = IsolationLevel.ReadUncommitted;

        /// <summary>
        /// Indicating whether the blocks are immutable or not.
        /// IsImmutable true disables the ability to update or delete history records, and disables updates on main blocks.
        /// Default is false.
        /// </summary>
        public bool IsImmutable { get; init; } = false;

        /// <summary>
        /// IRREVERSIBLE OPERATION:
        /// Enables encryption of table names in the database. This has to be enabled on first creation of the database, 
        /// as it changes how tables are named. Changing this later will make existing tables inaccessible.
        /// Default is false.
        /// </summary>
        public bool EncryptedTableNames { get; init; } = false;
    }
}
