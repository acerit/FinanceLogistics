-- R1.04.A1 candidate. Run only on isolated, backed-up M1 TEST with writers stopped.
-- No template registration, policy activation, historical row update or database switch.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test'
    THROW 51000, 'WRONG_DATABASE: M1 TEST only.', 1;
IF OBJECT_ID(N'src.PoUpdateLine',N'U') IS NULL
    THROW 51001, 'PO_TABLE_MISSING', 1;
IF COL_LENGTH(N'src.PoUpdateLine',N'ProductLine') IS NOT NULL
    THROW 51002, 'PRODUCT_LINE_ALREADY_EXISTS: inspect, do not repeat.', 1;
IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'src.PoUpdateLine')) <> 21
    THROW 51003, 'PO_BASELINE_SCHEMA_MISMATCH', 1;
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'src.PoUpdateLine')
    AND name=N'LineDescription' AND system_type_id=231 AND max_length=4000 AND is_nullable=1)
    THROW 51004, 'PO_BASELINE_DESCRIPTION_MISMATCH', 1;
IF COL_LENGTH(N'src.LogisticsNkLine',N'HasEec') <> 1 OR COL_LENGTH(N'src.LogisticsNkLine',N'HasEec') IS NULL
    THROW 51005, 'M1_02_BASELINE_REQUIRED', 1;
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'src.PoUpdateLine')
    AND name=N'CK_PoUpdateLine_Source' AND is_disabled=0 AND is_not_trusted=0)
    THROW 51006, 'PO_SOURCE_CONSTRAINT_NOT_TRUSTED', 1;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @Before bigint, @After bigint, @NonNull bigint;
    SELECT @Before=COUNT_BIG(*) FROM src.PoUpdateLine WITH(TABLOCKX,HOLDLOCK);
    ALTER TABLE src.PoUpdateLine ADD ProductLine nvarchar(500) NULL;
    EXEC sys.sp_executesql N'SELECT @After=COUNT_BIG(*), @NonNull=COUNT_BIG(ProductLine) FROM src.PoUpdateLine;',
        N'@After bigint OUTPUT,@NonNull bigint OUTPUT', @After OUTPUT,@NonNull OUTPUT;
    IF @After<>@Before OR @NonNull<>0
        THROW 51007, 'PO_MIGRATION_DATA_CHECK_FAILED', 1;
    COMMIT;
    SELECT DB_NAME() AS DatabaseName,@Before AS RowsBefore,@After AS RowsAfter,@NonNull AS NonNullProductLine;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK;
    THROW;
END CATCH;
SELECT COUNT(*) AS TotalColumns FROM sys.columns WHERE object_id=OBJECT_ID(N'src.PoUpdateLine');
SELECT name,TYPE_NAME(user_type_id) AS DataType,max_length,is_nullable FROM sys.columns
WHERE object_id=OBJECT_ID(N'src.PoUpdateLine') AND name=N'ProductLine';
SELECT N'R1_04_A1_PO_SCHEMA_PASS' AS Result;
