-- Run ONLY in a separately restored, isolated M1 test database after backup verification.
-- No activation, no template seed, no data update, no USE switching.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test'
    THROW 51000, 'Wrong database: select FinanceLogistics_Dev_M1_Test explicitly.', 1;
IF OBJECT_ID(N'src.LogisticsNkLine', N'U') IS NULL
    THROW 51001, 'Expected source table missing.', 1;
-- Refuse the superseded candidate schema as well. Never rename or drop automatically.
IF COL_LENGTH(N'src.LogisticsNkLine', 'HasHsnl') IS NOT NULL
    THROW 51005, 'Superseded HasHsnl column exists. Stop and inspect schema.', 1;
IF COL_LENGTH(N'src.LogisticsNkLine', 'HasEec') IS NOT NULL
    THROW 51002, 'HasEec already exists. Inspect existing migration; do not repeat.', 1;
IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'src.LogisticsNkLine')) <> 60
    THROW 51003, 'Expected 60-column baseline differs. Inspect schema.', 1;
IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'src.LogisticsNkLine') AND name IN ('TransactionDate','Rmn','EecPaymentDate','CocPaymentDate') AND is_nullable=1) <> 4
    THROW 51004, 'Expected legacy fields missing or changed.', 1;
BEGIN TRY
    BEGIN TRANSACTION;
    ALTER TABLE src.LogisticsNkLine ADD HasEec char(1) NULL;
    -- Dynamic batch compiles only after the new column exists.
    EXEC sys.sp_executesql N'ALTER TABLE src.LogisticsNkLine WITH CHECK ADD CONSTRAINT CK_LogisticsNkLine_HasEec CHECK (HasEec IS NULL OR (SourceCode = ''NK_1000'' AND HasEec COLLATE Latin1_General_100_BIN2 IN (''Y'',''N'')));';
    COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK;
    THROW;
END CATCH;
SELECT c.name, TYPE_NAME(c.user_type_id) AS DataType,c.max_length,c.is_nullable
FROM sys.columns c WHERE c.object_id=OBJECT_ID(N'src.LogisticsNkLine') AND c.name IN ('HasEec','EecPaymentDate','CocPaymentDate');
SELECT name,is_disabled,is_not_trusted FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'src.LogisticsNkLine') AND name='CK_LogisticsNkLine_HasEec';

SELECT COUNT(*) AS TotalColumns FROM sys.columns WHERE object_id=OBJECT_ID(N'src.LogisticsNkLine');
EXEC sys.sp_executesql N'SELECT SourceCode, COUNT_BIG(*) AS TotalRows, COUNT_BIG(HasEec) AS NonNullHasEec
FROM src.LogisticsNkLine GROUP BY SourceCode ORDER BY SourceCode;';
