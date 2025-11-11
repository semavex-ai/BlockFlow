CREATE OR ALTER PROCEDURE CreatePreventTriggers
    @SchemaName NVARCHAR(128),
    @TableName NVARCHAR(128)
AS
BEGIN
    DECLARE @TriggerName NVARCHAR(256);
    DECLARE @SQL NVARCHAR(MAX);

    -- History trigger
    SET @TriggerName = 'prevent_update_delete_' + @TableName + '_history';
    IF OBJECT_ID(@TriggerName, 'TR') IS NULL
    BEGIN
        SET @SQL = '
        CREATE TRIGGER ' + QUOTENAME(@TriggerName) + '
        ON ' + QUOTENAME(@SchemaName) + '.' + QUOTENAME(@TableName + '_history') + '
        INSTEAD OF UPDATE, DELETE
        AS
        BEGIN
            THROW 50001, ''History table is immutable — updates and deletes are not allowed.'', 1;
        END';
        EXEC(@SQL);
    END;

    -- Block trigger
    SET @TriggerName = 'prevent_update_' + @TableName;
    IF OBJECT_ID(@TriggerName, 'TR') IS NULL
    BEGIN
        SET @SQL = '
        CREATE TRIGGER ' + QUOTENAME(@TriggerName) + '
        ON ' + QUOTENAME(@SchemaName) + '.' + QUOTENAME(@TableName) + '
        INSTEAD OF UPDATE
        AS
        BEGIN
            THROW 50002, ''Updates on blocks are not allowed.'', 1;
        END';
        EXEC(@SQL);
    END;
END;

CREATE OR ALTER PROCEDURE DropPreventTriggers
    @SchemaName NVARCHAR(128),
    @TableName NVARCHAR(128)
AS
BEGIN
    DECLARE @SQL NVARCHAR(MAX);
    DECLARE @TriggerName NVARCHAR(256);

    -- Drop history trigger if exists
    SET @TriggerName = 'prevent_update_delete_' + @TableName + '_history';
    IF OBJECT_ID(@TriggerName, 'TR') IS NOT NULL
    BEGIN
        SET @SQL = 'DROP TRIGGER ' + QUOTENAME(@SchemaName) + '.' + QUOTENAME(@TriggerName) + ';';
        EXEC(@SQL);
    END;

    -- Drop block trigger if exists
    SET @TriggerName = 'prevent_update_' + @TableName;
    IF OBJECT_ID(@TriggerName, 'TR') IS NOT NULL
    BEGIN
        SET @SQL = 'DROP TRIGGER ' + QUOTENAME(@SchemaName) + '.' + QUOTENAME(@TriggerName) + ';';
        EXEC(@SQL);
    END;
END;
