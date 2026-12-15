/* M1.03.02A - DEV foundation only. No upload activation or historical rewrites.
   One-time migration. On a repeat or unexpected state, stop without changing data. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
    THROW 51000,'EXPECTED_DEV_PORTAL_LOCALDB',1;
IF @@TRANCOUNT<>0 THROW 51000,'OPEN_TRANSACTION_NOT_ALLOWED',1;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'src.PoExportLine') IS NOT NULL OR EXISTS(SELECT 1 FROM cfg.SourceType WHERE SourceCode='PO_EXPORT')
        THROW 51000,'PO_EXPORT_FOUND_REVIEW_EXISTING_STATE',1;
    IF NOT EXISTS(SELECT 1 FROM cfg.SourceType s JOIN cfg.SourceScope sc ON sc.SourceCode=s.SourceCode
        WHERE s.SourceCode='PO_UPDATED' AND s.SourceName=N'PO_IMPORT' AND s.OwnerRoleCode='FINANCE' AND s.IsActive=1 AND sc.ScopeCode='FINANCE_SHARED')
        THROW 51000,'PO_IMPORT_BASELINE_REQUIRED',1;
    IF (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1 AND OwnerRoleCode='FINANCE')<>6
        OR (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1 AND OwnerRoleCode='LOGISTICS')<>9
        THROW 51000,'UNEXPECTED_ACTIVE_SOURCE_BASELINE',1;
    IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING'))
        THROW 51000,'PROCESSING_QUEUE_NOT_IDLE',1;
    IF EXISTS(SELECT 1 FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1)
       OR EXISTS(SELECT 1 FROM sys.check_constraints WHERE is_disabled=1 OR is_not_trusted=1)
        THROW 51000,'EXISTING_CONSTRAINT_HEALTH_FAILED',1;
    IF (SELECT COUNT(*) FROM sys.triggers WHERE is_disabled=0 AND name IN
       ('TR_PoReleaseReview_AppendOnly','TR_PoSiteRelease_AppendOnly','TR_LogisticsHandoffBinding_AppendOnly'))<>3
        THROW 51000,'APPEND_ONLY_BASELINE_REQUIRED',1;

    CREATE TABLE src.PoExportLine(
        SourceLineId bigint IDENTITY(1,1) NOT NULL,
        BatchId bigint NOT NULL,
        RawRowId bigint NOT NULL,
        SourceCode varchar(40) NOT NULL,
        [SequenceReference] nvarchar(500) NULL,
        [CustomerCode] nvarchar(500) NULL,
        [OrderReference] nvarchar(500) NOT NULL,
        [CustomerName] nvarchar(4000) NULL,
        [Address] nvarchar(4000) NULL,
        [TaxNumber] nvarchar(500) NULL,
        [CreatedDate] date NOT NULL,
        [IssuedDate] date NULL,
        [InvoiceSeries] nvarchar(500) NULL,
        [InvoiceNumber] nvarchar(500) NULL,
        [InvoiceStatus] nvarchar(4000) NULL,
        [PaymentMethod] nvarchar(4000) NULL,
        [ProductDescription] nvarchar(4000) NULL,
        [UnitOfMeasure] nvarchar(4000) NULL,
        [Quantity] decimal(38,18) NULL,
        [UnitPrice] decimal(38,18) NULL,
        [Amount] decimal(38,18) NULL,
        [Discount] decimal(38,18) NULL,
        [VatRate] nvarchar(4000) NULL,
        [VatAmount] decimal(38,18) NULL,
        [TotalAmount] decimal(38,18) NULL,
        [NoCharge] bit NULL,
        CONSTRAINT PK_PoExportLine PRIMARY KEY(SourceLineId),
        CONSTRAINT UQ_PoExportLine_Raw UNIQUE(RawRowId),
        CONSTRAINT FK_PoExportLine_Batch FOREIGN KEY(BatchId,SourceCode) REFERENCES ingest.ImportBatch(BatchId,SourceCode),
        CONSTRAINT FK_PoExportLine_Raw FOREIGN KEY(RawRowId,BatchId) REFERENCES ingest.RawRow(RawRowId,BatchId),
        CONSTRAINT CK_PoExportLine_Source CHECK(SourceCode='PO_EXPORT'),
        CONSTRAINT CK_PoExportLine_Order CHECK(LEN(LTRIM(RTRIM(OrderReference)))>=4)
    );
    CREATE INDEX IX_PoExportLine_Batch ON src.PoExportLine(BatchId);
    INSERT cfg.SourceType(SourceCode,SourceName,OwnerRoleCode,IsActive)
        VALUES('PO_EXPORT',N'PO_EXPORT','FINANCE',0);
    INSERT cfg.SourceScope(SourceCode,ScopeCode) VALUES('PO_EXPORT','FINANCE_SHARED');
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
SELECT SourceCode,SourceName,OwnerRoleCode,IsActive FROM cfg.SourceType WHERE SourceCode IN('PO_UPDATED','PO_EXPORT');
SELECT OwnerRoleCode,COUNT(*) AS ActiveSources FROM cfg.SourceType WHERE IsActive=1 GROUP BY OwnerRoleCode;
SELECT COUNT_BIG(*) AS PoExportLines FROM src.PoExportLine;
SELECT COUNT(*) AS BusinessAndMetadataColumns FROM sys.columns WHERE object_id=OBJECT_ID(N'src.PoExportLine');
PRINT 'M10302A_DEV_SCHEMA_PASS_INACTIVE';
