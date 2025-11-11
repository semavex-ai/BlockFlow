using BlockFlow.Core.Helpers;
using BlockFlow.Core.Models;
using Dapper;
using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Security.Cryptography;

namespace BlockFlow.Core
{
    /// <summary>
    /// Base DbContext for BlockFlow applications
    /// Supported databases: PostgreSQL
    /// </summary>
    /// <typeparam name="TConnection"></typeparam>
    public class BlockFlowDbContext<TConnection> where TConnection : DbConnection, new()
    {
        private readonly BlockFlowOptions _options;
        private static Dictionary<Type, string> ApplicationBlocks { get; set; } = [];
        private BlockFlowDbContext(BlockFlowOptions options)
        {
            _options = options;
        }

        #region Initialization
        public static BlockFlowDbContext<TConnection>? Create(BlockFlowOptions options)
        {
            return CreateAsync(options).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Creates an instance of BlockFlowDbContext after validating options and initializing the database.
        /// Database initialization includes creating necessary schemas, main block table and its history, and triggers based on the provided options.
        /// </summary>
        /// <param name="options"></param>
        /// <returns>An instance of BlockFlowDbContext</returns>
        public static async Task<BlockFlowDbContext<TConnection>?> CreateAsync(BlockFlowOptions options)
        {           
            Console.ForegroundColor = ConsoleColor.Cyan;
            
            Console.WriteLine(Environment.NewLine + "==============================" + Environment.NewLine);
            Console.WriteLine("BlockFlowDbContext Initialization started." + Environment.NewLine);

            Console.ForegroundColor = ConsoleColor.Yellow;

            Console.WriteLine("Validating License...");
            bool isLicenseValid = await ValidateLicenseAsync();

            if (isLicenseValid)
            {
                Console.WriteLine("Validating BlockFlow options and creating context..." + Environment.NewLine);

                var context = await ValidateAndCreateContextAsync(options);

                Console.WriteLine("Initializing database..." + Environment.NewLine);

                await context.InitializeDatabaseAsync();

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("BlockFlow DB Context has been created successfully!");

                return context;
            }

            return null;
        }

        private static async Task<bool> ValidateLicenseAsync()
        {
            if (DateTime.UtcNow > DateTime.Parse("2026-03-01"))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("License has expired on 2026-03-01. Please contact support to renew your license." + Environment.NewLine);

                return false;
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("License is valid until 2026-03-01!" + Environment.NewLine);
                Console.ForegroundColor = ConsoleColor.Yellow;

                return true;
            }
        }

        private static async Task<BlockFlowDbContext<TConnection>> ValidateAndCreateContextAsync(BlockFlowOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            var allBlockTypes = BlockHelper.GetAllBlockTypes();

            Console.ForegroundColor = ConsoleColor.White;
            foreach (var blockType in allBlockTypes)
            {
                var blockName = options.EncryptedTableNames ? await Block<BlockBase>.BuildBlockName(blockType) : blockType.Name.ToLower();
                ApplicationBlocks.Add(blockType, blockName);

                Console.WriteLine($"Registered block: {blockType.FullName} as {options.DefaultSchema}.{blockName}");
            }
            Console.ForegroundColor = ConsoleColor.Yellow;

            Console.WriteLine();

            if (ApplicationBlocks.Count < 1)
                throw new Exception("At least one application block is required");

            return new BlockFlowDbContext<TConnection>(options);
        }

        private async Task InitializeDatabaseAsync()
        {
            List<string> queries = [];
            if (typeof(TConnection).Name == "NpgsqlConnection")
            {
                queries.Add("BlockFlow.Core.DbBasics.PostgreSQL.create_schema.sql");
                queries.Add("BlockFlow.Core.DbBasics.PostgreSQL.prevent_modifications_triggers.sql");
            }
            else if (typeof(TConnection).Name == "SqlConnection")
            {
                queries.Add("BlockFlow.Core.DbBasics.SqlServer.create_schema.sql");
                queries.Add("BlockFlow.Core.DbBasics.SqlServer.prevent_modifications_triggers.sql");
            }
            else
                throw new NotSupportedException($"The connection type {typeof(TConnection)} is not supported.");

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            foreach(var query in queries)
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(query);
                using StreamReader reader = new(stream!);
                string text = (await reader.ReadToEndAsync()).Replace("[DEFAULT_SCHEMA]", _options.DefaultSchema);
                await connection.ExecuteAsync(text, null, commandType: CommandType.Text);
            }  

            await InitializeApplicationBlocksAsync(connection);
        }

        /// <summary>
        /// Here you add each block in your application
        /// </summary>
        private async Task InitializeApplicationBlocksAsync(TConnection connection)
        {
            using var trn = await connection.BeginTransactionAsync();

            try
            {               
                foreach (var block in ApplicationBlocks)
                {
                    await BuildBlockQuery(connection, trn, block.Value);
                }

                await trn.CommitAsync();
            }
            catch (Exception)
            {
                await trn.RollbackAsync();

                throw;
            }
        }

        private async Task<bool> BuildBlockQuery(TConnection connection, DbTransaction transaction, string blockName)
        {
            if (typeof(TConnection).Name == "NpgsqlConnection")
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BlockFlow.Core.DbBasics.PostgreSQL.create_block.sql");
                using StreamReader reader = new(stream!);
                string text = (await reader.ReadToEndAsync())
                    .Replace("[DEFAULT_SCHEMA]", _options.DefaultSchema)
                    .Replace("[BLOCK_NAME]", blockName);
                await connection.ExecuteAsync(text, null, commandType: CommandType.Text, transaction: transaction);

                if (_options.IsImmutable)
                {
                    await connection.ExecuteAsync(
                        "SELECT public.create_block_trigger_if_not_exists(@tableSchema, @blockName);",
                        new { tableSchema = _options.DefaultSchema, blockName });

                    await connection.ExecuteAsync(
                        "SELECT public.create_history_trigger_if_not_exists(@tableSchema, @blockName);",
                        new { tableSchema = _options.DefaultSchema, blockName });
                }
                else
                {
                    await connection.ExecuteAsync($"drop trigger if exists prevent_update_{blockName} on {_options.DefaultSchema}.\"{blockName}\"");
                    await connection.ExecuteAsync($"drop trigger if exists prevent_update_delete_{blockName}_history on {_options.DefaultSchema}.\"{blockName}_history\"");
                }
            }
            else if (typeof(TConnection).Name == "SqlConnection")
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BlockFlow.Core.DbBasics.SqlServer.create_block.sql");
                using StreamReader reader = new(stream!);
                string text = (await reader.ReadToEndAsync())
                    .Replace("[DEFAULT_SCHEMA]", _options.DefaultSchema)
                    .Replace("[BLOCK_NAME]", blockName);
                await connection.ExecuteAsync(text, null, commandType: CommandType.Text, transaction: transaction);

                if (_options.IsImmutable)
                {
                    await connection.ExecuteAsync("EXEC CreatePreventTriggers @SchemaName, @TableName", 
                        new { SchemaName = _options.DefaultSchema, TableName = blockName });
                }
                else
                {
                    await connection.ExecuteAsync("EXEC DropPreventTriggers @SchemaName, @TableName",
                        new { SchemaName = _options.DefaultSchema, TableName = blockName });
                }
            }
            else            
                throw new NotSupportedException($"The connection type {typeof(TConnection)} is not supported.");

            return true;
        }

        /// <summary>
        /// Get all registered blocks in the application.
        /// </summary>
        /// <returns>Returns a dictionary with Type as key and block name as value, that represent the name of the created DB table.</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public Dictionary<Type, string> GetRegisteredBlocks()
        {
            return ApplicationBlocks;
        }
        #endregion

        /// <summary>
        /// Find an element by its block Id
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="id"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>And object of type T?</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<T?> FindAsync<T>(long blockId, int commandTimeout = 30) where T : BlockBase, new()
        {
            string blockName = GetBlockName<T>();

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            DynamicParameters parameters = new();
            parameters.Add("@id", blockId);
            using var trn = await connection.BeginTransactionAsync(_options.TransactionIsolationLevel);
            var block = await connection.QueryFirstOrDefaultAsync<Block<T>>($"SELECT * FROM {_options.DefaultSchema}.\"{blockName}\" WHERE id = @id LIMIT 1", parameters, commandTimeout: commandTimeout, commandType: CommandType.Text, transaction: trn);

            if (block != null)
                return await GetElementAsync<T>(block);

            return null;
        }

        /// <summary>
        /// Get element history by its block Id
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="blockId"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>IEnumerable of type T</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<IEnumerable<T>?> FindHistoryAsync<T>(long blockId, int commandTimeout = 60) where T : BlockBase, new()
        { 
            var blocksHistory = await GetBlockHistoryAsync<T>(blockId, commandTimeout);

            return await GetElementHistoryAsync(blocksHistory);
        }

        /// <summary>
        /// Get elements created between dateFrom and dateTo
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="dateFrom"></param>
        /// <param name="dateTo"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>IEnumerable of type T</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<IEnumerable<T>> GetElementsBetweenDatesAsync<T>(DateTime dateFrom, DateTime dateTo, int commandTimeout = 60) where T : BlockBase, new()
        {
            var blocks = await GetBlocksAsync<T>(dateFrom, dateTo, commandTimeout);

            return await GetElementsAsync(blocks);
        }

        /// <summary>
        /// Get block by its Id
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="blockId"></param>
        /// <returns>Block of type T</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<Block<T>?> GetBlockAsync<T>(long blockId, int commandTimeout = 30) where T : BlockBase, new()
        {
            string blockName = GetBlockName<T>();
            string query = $"select * from {_options.DefaultSchema}.\"{blockName}\" where id = @blkid";

            DynamicParameters parameters = new();
            parameters.Add("@blkid", blockId);

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = connection.BeginTransaction(_options.TransactionIsolationLevel);
            return await connection.QueryFirstOrDefaultAsync<Block<T>>(query.ToString(), parameters, commandTimeout: commandTimeout, commandType: CommandType.Text, transaction: trn);
        }

        /// <summary>
        /// Get block name for type T
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="dateFrom"></param>
        /// <param name="dateTo"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>IEnumerable of Block of type T</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<IEnumerable<Block<T>>?> GetBlocksAsync<T>(DateTime dateFrom, DateTime dateTo, int commandTimeout = 60) where T : BlockBase, new()
        {
            string blockName = GetBlockName<T>();
            string query = $"select * from {_options.DefaultSchema}.\"{blockName}\" " +
                            $"where createddate between @dateFrom and @dateTo";

            DynamicParameters parameters = new();
            parameters.Add("@dateFrom", dateFrom);
            parameters.Add("@dateTo", dateTo);

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = connection.BeginTransaction(_options.TransactionIsolationLevel);
            return await connection.QueryAsync<Block<T>>(query.ToString(), parameters, commandTimeout: commandTimeout, commandType: CommandType.Text, transaction: trn);
        }

        /// <summary>
        /// Get block history by its block Id
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="blockId"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>IEnumerable of BlockHistory of type T</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<IEnumerable<BlockHistory<T>>?> GetBlockHistoryAsync<T>(long blockId, int commandTimeout = 60) where T : BlockBase, new()
        {
            string blockName = GetBlockName<T>();
            string query = $"SELECT * FROM {_options.DefaultSchema}.\"{blockName}_history\" WHERE blockid = @blockId";

            DynamicParameters parameters = new();
            parameters.Add("@blockId", blockId);

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = connection.BeginTransaction(_options.TransactionIsolationLevel);
            return await connection.QueryAsync<BlockHistory<T>>(query, parameters, commandTimeout: commandTimeout, commandType: CommandType.Text, transaction: trn);
        }

        private async Task<T?> GetElementAsync<T>(Block<T> block) where T : BlockBase, new()
        {
            CryptHelper crypt = new(_options.EncryptionKey, _options.EncryptionIV);

            var decryptedObject = await crypt.AES_Decrypt(block.Data);
            // Convert the Byte array to object
            var element = ByteaHelper.ByteArrayToObject<T>(decryptedObject);

            if (element != null)
            {
                element.BlkId = block.Id;
                
                return element;
            }

            return null;
        }

        private async Task<List<T>> GetElementsAsync<T>(IEnumerable<Block<T>>? blocks) where T : BlockBase, new()
        {
            List<T> result = [];

            if (blocks != null)
            {
                CryptHelper crypt = new(_options.EncryptionKey, _options.EncryptionIV);

                foreach (var block in blocks)
                {
                    var decryptedObject = await crypt.AES_Decrypt(block.Data);
                    // Convert the Byte array to object
                    var element = ByteaHelper.ByteArrayToObject<T>(decryptedObject);

                    if (element != null)
                    {
                        element.BlkId = block.Id;
                        result.Add(element);
                    }
                }
            }

            return result;
        }

        private async Task<List<T>> GetElementHistoryAsync<T>(IEnumerable<BlockHistory<T>>? blockHistory) where T : BlockBase, new()
        {
            List<T> result = [];

            if (blockHistory != null)
            {
                CryptHelper crypt = new(_options.EncryptionKey, _options.EncryptionIV);

                foreach (var block in blockHistory)
                {
                    var decryptedObject = await crypt.AES_Decrypt(block.Data);
                    // Convert the Byte array to object
                    var element = ByteaHelper.ByteArrayToObject<T>(decryptedObject);

                    if (element != null)
                    {
                        element.BlkId = block.BlockId;
                        result.Add(element);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Add a new block
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="entity"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>Boolean</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<bool> AddAsync<T>(T entity, int commandTimeout = 30) where T : BlockBase, new()
        {
            string blockName = GetBlockName<T>();

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted);

            try
            {
                var dataBytea = ByteaHelper.ObjectToByteArray(entity);

                if (dataBytea != null)
                {
                    CryptHelper crypt = new(_options.EncryptionKey, _options.EncryptionIV);

                    var data = await crypt.AES_Encrypt(dataBytea); // Encryt the converted byte array
                    var hash = await CryptHelper.ComputeSHA256(dataBytea);

                    DynamicParameters parameters = new();
                    parameters.Add("@chainindex", 1);
                    parameters.Add("@createddate", DateTime.UtcNow);
                    parameters.Add("@data", data);
                    parameters.Add("@hash", hash);

                    var query = $"insert into {_options.DefaultSchema}.\"{blockName}\" (chainindex, createddate, data, hash) values(@chainindex, @createddate, @data, @hash)";

                    int result = await connection.ExecuteAsync(query, parameters, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);

                    // 1 is the number of affected rows
                    if (result == 1)
                    {
                        await trn.CommitAsync();
                        return true;
                    }
                    else
                        await trn.RollbackAsync();
                }

                return false;
            }
            catch (Exception)
            {
                await trn.RollbackAsync();

                throw;
            }
        }

        /// <summary>
        /// Update an existing block
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="entity"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>Boolean</returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="KeyNotFoundException"></exception>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<bool> UpdateAsync<T>(T entity, int commandTimeout = 30) where T : BlockBase, new()
        {
            if (entity.BlkId <= 0)
                throw new ArgumentException("The block to update must have a valid BlkId.");

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted);

            try
            {
                var dataBytea = ByteaHelper.ObjectToByteArray(entity);

                if (dataBytea != null)
                {
                    string blockName = GetBlockName<T>();
                    int result = 0;

                    string getExisting = $"select * from {_options.DefaultSchema}.\"{blockName}\" where id = @blockid LIMIT 1";

                    DynamicParameters blkParams = new();
                    blkParams.Add("@blockid", entity.BlkId, DbType.Int64);
                    var existingBlock = await connection.QueryFirstOrDefaultAsync<Block<T>>(getExisting, blkParams, commandTimeout: commandTimeout, commandType: CommandType.Text, transaction: trn)
                                            ?? throw new KeyNotFoundException($"Block with Id {entity.BlkId} not found."); 

                    DynamicParameters historyParameters = new();
                    historyParameters.Add("@blockid", entity.BlkId);
                    historyParameters.Add("@chainindex", existingBlock.ChainIndex);
                    historyParameters.Add("@createddate", DateTime.UtcNow);
                    historyParameters.Add("@updateddate", existingBlock.UpdatedDate);
                    historyParameters.Add("@data", existingBlock.Data);
                    historyParameters.Add("@prevhash", existingBlock.PrevHash);
                    historyParameters.Add("@hash", existingBlock.Hash);
                    var saveHistoryQuery = $"insert into {_options.DefaultSchema}.\"{blockName}_history\" (blockid, chainindex, createddate, updateddate, data, prevhash, hash) " +
                                            "values(@blockid, @chainindex, @createddate, @updateddate, @data, @prevhash, @hash)";

                    result += await connection.ExecuteAsync(saveHistoryQuery, historyParameters, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);

                    var deleteQuery = $"delete from {_options.DefaultSchema}.\"{blockName}\" where id = @blockid";
                    result += await connection.ExecuteAsync(deleteQuery, new { blockid = entity.BlkId }, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);

                    CryptHelper crypt = new(_options.EncryptionKey, _options.EncryptionIV);
                    var encryptedData = await crypt.AES_Encrypt(dataBytea);
                    var newHash = await CryptHelper.ComputeSHA256(dataBytea, existingBlock.Hash);

                    DynamicParameters parameters = new();
                    parameters.Add("@id", entity.BlkId);
                    parameters.Add("@chainindex", existingBlock.ChainIndex + 1);
                    parameters.Add("@createddate", existingBlock.CreatedDate);
                    parameters.Add("@updateddate", DateTime.UtcNow);
                    parameters.Add("@data", encryptedData);
                    parameters.Add("@prevhash", existingBlock.Hash);
                    parameters.Add("@hash", newHash);

                    var updateQuery = $"insert into {_options.DefaultSchema}.\"{blockName}\" (id, chainindex, createddate, updateddate, data, prevhash, hash)" +
                                 "values(@id, @chainindex, @createddate, @updateddate, @data, @prevhash, @hash)";

                    result += await connection.ExecuteAsync(updateQuery, parameters, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);

                    // 3 is the number of affected rows (1 for history insert, 1 for delete, 1 for insert)
                    if (result == 3)
                    {
                        await trn.CommitAsync();
                        return true;
                    }
                    else
                        await trn.RollbackAsync();
                } 

                return false;
            }
            catch (Exception)
            {
                await trn.RollbackAsync();

                throw;
            }
        }

        /// <summary>
        /// Delete an existing block by its Id.
        /// When hardDelete is set to true, it removes the block and its history permanently.
        /// When hardDelete is false, it saves the current block state to history before deletion.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="blockId"></param>
        /// <param name="hardDelete"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>Number of deleted rows</returns>
        /// <exception cref="InvalidOperationException"></exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="KeyNotFoundException"></exception>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<int> DeleteAsync<T>(long blockId, bool hardDelete = false, int commandTimeout = 30) where T : BlockBase, new()
        {
            if (hardDelete && _options.IsImmutable)
                throw new InvalidOperationException("Hard delete is not allowed when the BlockFlow context is set to immutable.");

            if (blockId <= 0)
                throw new ArgumentException("The block to update must have a valid BlkId.");

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted);

            try
            {
                int result = 0;

                string blockName = GetBlockName<T>();
                string getExisting = $"select * from {_options.DefaultSchema}.\"{blockName}\" where id = @blockid LIMIT 1";

                DynamicParameters blkParams = new();
                blkParams.Add("@blockid", blockId, DbType.Int64);
                var existingBlock = await connection.QueryFirstOrDefaultAsync<Block<T>>(getExisting, blkParams, commandTimeout: commandTimeout, commandType: CommandType.Text, transaction: trn)
                                        ?? throw new KeyNotFoundException($"Block with Id {blockId} not found.");

                if (!hardDelete)
                {
                    // If soft delete, save to history first
                    DynamicParameters historyParameters = new();
                    historyParameters.Add("@blockid", blockId);
                    historyParameters.Add("@chainindex", existingBlock.ChainIndex);
                    historyParameters.Add("@createddate", DateTime.UtcNow);
                    historyParameters.Add("@updateddate", existingBlock.UpdatedDate);
                    historyParameters.Add("@data", existingBlock.Data);
                    historyParameters.Add("@prevhash", existingBlock.PrevHash);
                    historyParameters.Add("@hash", existingBlock.Hash);
                    var saveHistoryQuery = $"insert into {_options.DefaultSchema}.\"{blockName}_history\" (blockid, chainindex, createddate, updateddate, data, prevhash, hash) " +
                                            "values(@blockid, @chainindex, @createddate, @updateddate, @data, @prevhash, @hash)";

                    result += await connection.ExecuteAsync(saveHistoryQuery, historyParameters, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);
                }
                else
                {
                    // If hard delete, also delete history records
                    var deleteHistoryQuery = $"delete from {_options.DefaultSchema}.\"{blockName}_history\" where blockid = @blockid";
                    result += await connection.ExecuteAsync(deleteHistoryQuery, new { blockid = blockId }, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);
                }


                var deleteQuery = $"delete from {_options.DefaultSchema}.\"{blockName}\" where id = @blockid";
                result += await connection.ExecuteAsync(deleteQuery, new { blockid = blockId }, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);

                await trn.CommitAsync();
                return result;
            }
            catch (Exception)
            {
                await trn.RollbackAsync();

                throw;
            }
        }

        /// <summary>
        /// Delete all blocks of type T. 
        /// When hardDelete is set to true, it removes all blocks and their history permanently.
        /// When hardDelete is false, it saves the current blocks state to history before deletion.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="hardDelete"></param>
        /// <param name="commandTimeout"></param>
        /// <returns>Number of deleted rows</returns>
        /// <exception cref="InvalidOperationException"></exception>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<int> DeleteAllAsync<T>(bool hardDelete = false, int commandTimeout = 30) where T : BlockBase, new()
        {
            if (hardDelete && _options.IsImmutable)
                throw new InvalidOperationException("Hard delete all is not allowed when the BlockFlow context is set to immutable.");

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted);

            try
            {
                int result = 0;

                string blockName = GetBlockName<T>();
                string getExisting = $"select * from {_options.DefaultSchema}.\"{blockName}\"";

                var existingBlocks = await connection.QueryAsync<Block<T>>(getExisting, null, commandTimeout: commandTimeout, commandType: CommandType.Text, transaction: trn);

                if (!hardDelete)
                {
                    foreach (var existingBlock in existingBlocks)
                    {
                        // If soft delete, save to history first
                        DynamicParameters historyParameters = new();
                        historyParameters.Add("@blockid", existingBlock.Id);
                        historyParameters.Add("@createddate", DateTime.UtcNow);
                        historyParameters.Add("@updateddate", existingBlock.UpdatedDate);
                        historyParameters.Add("@data", existingBlock.Data);
                        historyParameters.Add("@prevhash", existingBlock.PrevHash);
                        historyParameters.Add("@hash", existingBlock.Hash);
                        var saveHistoryQuery = $"insert into {_options.DefaultSchema}.\"{blockName}_history\" (blockid, createddate, updateddate, data, prevhash, hash) " +
                                                "values(@blockid, @createddate, @updateddate, @data, @prevhash, @hash)";

                        result += await connection.ExecuteAsync(saveHistoryQuery, historyParameters, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);
                    }                   
                }
                else
                {
                    // If hard delete, also delete history records
                    var deleteHistoryQuery = $"delete from {_options.DefaultSchema}.\"{blockName}_history\"";
                    result += await connection.ExecuteAsync(deleteHistoryQuery, null, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);
                }

                var deleteQuery = $"delete from {_options.DefaultSchema}.\"{blockName}\"";
                result += await connection.ExecuteAsync(deleteQuery, null, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);

                await trn.CommitAsync();
                return result;
            }
            catch (Exception)
            {
                await trn.RollbackAsync();

                throw;
            }
        }

        /// <summary>
        /// Verify the integrity of a block by its Id.
        /// It verifies both the block data hash and the linkage to the previous block's hash.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="blockId"></param>
        /// <returns>true if the block data and hash are valid, false otherwise</returns>
        /// <exception cref="KeyNotFoundException"></exception>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<bool> VerifyBlockAsync<T>(long blockId, int commandTimeout = 30) where T : BlockBase, new()
        {
            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted);

            try
            {
                string blockName = GetBlockName<T>();
                var query = $"SELECT id, data, prevhash, hash FROM {_options.DefaultSchema}.\"{blockName}\" WHERE id = @blockId";

                var block = await connection.QueryFirstOrDefaultAsync<Block<T>>(query, new { blockId }, trn, commandTimeout: commandTimeout, commandType: CommandType.Text)
                    ?? throw new KeyNotFoundException($"Block with Id {blockId} not found.");

                CryptHelper crypt = new(_options.EncryptionKey, _options.EncryptionIV);

                // ✅ Step 1: Recalculate the hash for the current data
                var decryptedData = await crypt.AES_Decrypt(block.Data);
                var recalculatedHash = await CryptHelper.ComputeSHA256(decryptedData, block.PrevHash);

                if (!CryptographicOperations.FixedTimeEquals(recalculatedHash, block.Hash))
                    return false;

                // ✅ Step 2: If previous hash exists, verify linkage
                if (block.PrevHash != null)
                {
                    var prevQuery = $"select hash FROM {_options.DefaultSchema}.\"{blockName}_history\" WHERE blockid = @blockId ORDER BY id DESC LIMIT 1";
                    var prevHash = await connection.QueryFirstOrDefaultAsync<byte[]>(prevQuery, new { blockId }, trn, commandTimeout: commandTimeout, commandType: CommandType.Text);

                    // If there was a previous block, ensure linkage
                    if (prevHash != null && !CryptographicOperations.FixedTimeEquals(prevHash, block.PrevHash))
                        return false;
                }

                await trn.CommitAsync();

                return true;
            }
            catch (Exception)
            {
                await trn.RollbackAsync();

                throw;
            }            
        }

        /// <summary>
        /// Validate the entire chain of blocks starting from the given block Id.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="blockId"></param>
        /// <returns>true if the entire chain is valid, false otherwise.</returns>
        [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
        public async Task<bool> VerifyChainAsync<T>(long blockId, int commandTimeout = 60) where T : BlockBase, new()
        {
            string blockName = GetBlockName<T>();

            using var connection = new TConnection();
            connection.ConnectionString = _options.ConnectionString;
            await connection.OpenAsync();

            using var trn = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted);

            try
            {
                // 🧱 Step 1: Get all blocks (history + current)
                var query = $@"
                SELECT id, chainindex, data, prevhash, hash
                FROM {_options.DefaultSchema}.""{blockName}_history""
                WHERE blockid = @blockId
                UNION ALL
                SELECT id, chainindex, data, prevhash, hash
                FROM {_options.DefaultSchema}.""{blockName}""
                WHERE id = @blockId
                ORDER BY chainindex ASC;";

                var blocks = (await connection.QueryAsync<Block<T>>(query, new { blockId }, trn, commandTimeout: commandTimeout, commandType: CommandType.Text)).ToList();

                if (blocks.Count == 0)
                    throw new KeyNotFoundException($"No chain found for Id {blockId}.");

                CryptHelper crypt = new(_options.EncryptionKey, _options.EncryptionIV);

                // 🧾 Step 2: Iterate and verify
                for (int i = 0; i < blocks.Count; i++)
                {
                    var current = blocks[i];
                    var decryptedData = await crypt.AES_Decrypt(current.Data);
                    var recalculatedHash = await CryptHelper.ComputeSHA256(decryptedData, current.PrevHash);

                    // ✅ Verify data integrity
                    if (!CryptographicOperations.FixedTimeEquals(recalculatedHash, current.Hash))
                        return false;

                    // ✅ Verify chain linkage
                    if (i > 0)
                    {
                        var previous = blocks[i - 1];
                        if (!CryptographicOperations.FixedTimeEquals(previous.Hash, current.PrevHash))
                            return false;
                    }
                }

                await trn.CommitAsync();

                return true; // ✅ All good — chain is valid
            }
            catch (Exception)
            {
                await trn.RollbackAsync();

                throw;
            }            
        }

        private static string GetBlockName<T>()
            where T : BlockBase, new()
        {
            var block = ApplicationBlocks[typeof(T)];

            return block ?? throw new KeyNotFoundException($"Block of type {typeof(T)} does not exist.");
        }
    }
}
