IF OBJECT_ID(N'[[DEFAULT_SCHEMA]].[[BLOCK_NAME]]', N'U') IS NULL
BEGIN
    CREATE TABLE [[DEFAULT_SCHEMA]].[[BLOCK_NAME]] (
        [id] BIGINT IDENTITY(1,1) NOT NULL,
        [chainindex] INT NOT NULL,
        [createddate] DATETIME2(3) NOT NULL,
        [updateddate] DATETIME2(3) NULL,
        [data] VARBINARY(MAX) NOT NULL,
        [prevhash] VARBINARY(MAX) NULL,
        [hash] VARBINARY(MAX) NOT NULL,
        CONSTRAINT [PK_[BLOCK_NAME]] PRIMARY KEY CLUSTERED ([id])
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes 
    WHERE name = 'idx_createddate_[BLOCK_NAME]' AND object_id = OBJECT_ID(N'[[DEFAULT_SCHEMA]].[[BLOCK_NAME]]')
)
BEGIN
    CREATE INDEX [idx_createddate_[BLOCK_NAME]] 
    ON [[DEFAULT_SCHEMA]].[[BLOCK_NAME]] ([createddate]);
END;


IF OBJECT_ID(N'[[DEFAULT_SCHEMA]].[[BLOCK_NAME]_history]', N'U') IS NULL
BEGIN
    CREATE TABLE [[DEFAULT_SCHEMA]].[[BLOCK_NAME]_history] (
        [id] BIGINT IDENTITY(1,1) NOT NULL,
        [blockid] BIGINT NOT NULL,
        [chainindex] INT NOT NULL,
        [createddate] DATETIME2(3) NOT NULL,
        [updateddate] DATETIME2(3) NULL,
        [data] VARBINARY(MAX) NOT NULL,
        [prevhash] VARBINARY(MAX) NULL,
        [hash] VARBINARY(MAX) NOT NULL,
        CONSTRAINT [PK_[BLOCK_NAME]_history] PRIMARY KEY CLUSTERED ([id])
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes 
    WHERE name = 'idx_blockid_[BLOCK_NAME]_history' AND object_id = OBJECT_ID(N'[[DEFAULT_SCHEMA]].[[BLOCK_NAME]_history]')
)
BEGIN
    CREATE INDEX [idx_blockid_[BLOCK_NAME]_history] 
    ON [[DEFAULT_SCHEMA]].[[BLOCK_NAME]_history] ([blockid]);
END;