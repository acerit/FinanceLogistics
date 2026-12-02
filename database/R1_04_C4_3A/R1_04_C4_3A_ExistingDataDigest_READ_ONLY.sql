SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0) <> 1
    THROW 51000, 'M1 TEST LocalDB only.', 1;
IF @@TRANCOUNT <> 0 THROW 51001, 'Fresh session required.', 1;
IF EXISTS (SELECT 1 FROM ops.ProcessingJob WHERE Status IN ('QUEUED','RUNNING'))
    THROW 51002, 'Stop writers and drain jobs first.', 1;
SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
DECLARE @out TABLE (TableName nvarchar(517) NOT NULL, [RowCount] bigint, Digest varchar(64));
DECLARE @id int,@table nvarchar(517),@order nvarchar(max),@stmt nvarchar(max),@n bigint,@hash varbinary(32);
BEGIN TRY
BEGIN TRAN;
DECLARE table_cursor CURSOR LOCAL FAST_FORWARD FOR
SELECT t.object_id,QUOTENAME(SCHEMA_NAME(t.schema_id))+N'.'+QUOTENAME(t.name)
FROM sys.tables t WHERE t.is_ms_shipped=0 AND NOT (SCHEMA_NAME(t.schema_id)='ingest' AND t.name IN ('PoReleaseReview','PoSiteRelease','LogisticsHandoffBinding')) ORDER BY 2;
OPEN table_cursor;
FETCH NEXT FROM table_cursor INTO @id,@table;
WHILE @@FETCH_STATUS=0
BEGIN
    SELECT @order=STRING_AGG(CONVERT(nvarchar(max),QUOTENAME(c.name)),N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
    FROM sys.indexes i JOIN sys.index_columns ic ON i.object_id=ic.object_id AND i.index_id=ic.index_id
    JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
    WHERE i.object_id=@id AND i.is_primary_key=1 AND ic.key_ordinal>0;
    IF @order IS NULL THROW 51010, 'Existing user table has no primary key; cannot generate stable digest.', 1;
    SET @stmt=N'SELECT @n=COUNT_BIG(*) FROM '+@table+N'; DECLARE @json nvarchar(max)=(SELECT * FROM '+@table+N' ORDER BY '+@order+N' FOR JSON PATH, INCLUDE_NULL_VALUES); SELECT @hash=HASHBYTES(''SHA2_256'',COALESCE(@json,N''[]''));';
    EXEC sys.sp_executesql @stmt,N'@n bigint OUTPUT,@hash varbinary(32) OUTPUT',@n OUTPUT,@hash OUTPUT;
    IF @hash IS NULL THROW 51011, 'Digest calculation failed.', 1;
    INSERT @out VALUES(@table,@n,CONVERT(varchar(64),@hash,2));
    FETCH NEXT FROM table_cursor INTO @id,@table;
END;
CLOSE table_cursor; DEALLOCATE table_cursor;
COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
SELECT TableName,[RowCount],Digest FROM @out ORDER BY TableName;
SELECT 'R1_04_C4_3A_EXISTING_DATA_DIGEST_COMPLETED';
