/* DEV ONLY. Separate immutable Export release snapshots; no change to Import or XK profiles. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
    THROW 51000,'EXPECTED_DEV_PORTAL_LOCALDB',1;
IF @@TRANCOUNT<>0 THROW 51000,'OPEN_TRANSACTION_NOT_ALLOWED',1;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'ingest.PoExportSiteRelease') IS NOT NULL THROW 51000,'EXPORT_RELEASE_ALREADY_EXISTS',1;
    IF OBJECT_ID(N'src.PoExportLine') IS NULL OR NOT EXISTS(SELECT 1 FROM cfg.SourceType WHERE SourceCode='PO_EXPORT' AND IsActive=1 AND OwnerRoleCode='FINANCE')
       OR (SELECT COUNT(*) FROM ingest.SubmissionRequirement WHERE SourceCode='PO_EXPORT' AND ScopeCode='FINANCE_SHARED')<>24
       OR NOT EXISTS(SELECT 1 FROM cfg.TemplateVersion WHERE SourceCode='PO_EXPORT' AND Status='APPROVED' AND JSON_VALUE(DefinitionJson,'$.profile')='PO_EXPORT_XLSX_V1_MONTHLY')
        THROW 51000,'M10302C_BASELINE_REQUIRED',1;
    IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'PROCESSING_QUEUE_NOT_IDLE',1;
    CREATE TABLE ingest.PoExportSiteRelease(
        ReleaseId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PoExportSiteRelease PRIMARY KEY,
        RequirementId bigint NOT NULL,
        PeriodId int NOT NULL,
        BatchId bigint NOT NULL,
        SourceCode varchar(40) NOT NULL CONSTRAINT DF_PoExportSiteRelease_Source DEFAULT 'PO_EXPORT',
        ScopeCode varchar(40) NOT NULL CONSTRAINT DF_PoExportSiteRelease_Scope DEFAULT 'FINANCE_SHARED',
        SiteCode nvarchar(20) NOT NULL,
        [RowCount] int NOT NULL,
        Workbook varbinary(max) NULL,
        WorkbookSha256 binary(32) NULL,
        ReleasedByUserId bigint NOT NULL,
        ReleasedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_PoExportSiteRelease_Time DEFAULT SYSUTCDATETIME(),
        Reason nvarchar(1000) NULL,
        CONSTRAINT UQ_PoExportSiteRelease_BatchSite UNIQUE(BatchId,SiteCode),
        CONSTRAINT FK_PoExportSiteRelease_Requirement FOREIGN KEY(RequirementId,PeriodId,SourceCode,ScopeCode) REFERENCES ingest.SubmissionRequirement(RequirementId,PeriodId,SourceCode,ScopeCode),
        CONSTRAINT FK_PoExportSiteRelease_Batch FOREIGN KEY(BatchId,RequirementId) REFERENCES ingest.ImportBatch(BatchId,RequirementId),
        CONSTRAINT FK_PoExportSiteRelease_BatchSource FOREIGN KEY(BatchId,SourceCode) REFERENCES ingest.ImportBatch(BatchId,SourceCode),
        CONSTRAINT FK_PoExportSiteRelease_Site FOREIGN KEY(SiteCode) REFERENCES cfg.Site(SiteCode),
        CONSTRAINT FK_PoExportSiteRelease_User FOREIGN KEY(ReleasedByUserId) REFERENCES sec.AppUser(UserId),
        CONSTRAINT CK_PoExportSiteRelease_Context CHECK(SourceCode='PO_EXPORT' AND ScopeCode='FINANCE_SHARED' AND SiteCode IN(N'1000',N'6000')),
        CONSTRAINT CK_PoExportSiteRelease_Workbook CHECK(([RowCount]=0 AND Workbook IS NULL AND WorkbookSha256 IS NULL) OR
            ([RowCount] BETWEEN 1 AND 10000 AND Workbook IS NOT NULL AND DATALENGTH(Workbook) BETWEEN 1 AND 10485760 AND WorkbookSha256 IS NOT NULL))
    );
    CREATE INDEX IX_PoExportSiteRelease_PeriodSite ON ingest.PoExportSiteRelease(PeriodId,SiteCode,ReleaseId);
    EXEC(N'CREATE TRIGGER ingest.TR_PoExportSiteRelease_AppendOnly ON ingest.PoExportSiteRelease AFTER UPDATE, DELETE AS BEGIN SET NOCOUNT ON; THROW 51000, ''EXPORT_RELEASE_APPEND_ONLY'', 1; END;');
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
SELECT COUNT(*) AS ExportReleaseRows FROM ingest.PoExportSiteRelease;
SELECT COUNT(*) AS ExportRequirements FROM ingest.SubmissionRequirement WHERE SourceCode='PO_EXPORT';
PRINT 'M10303_EXPORT_HANDOFF_SCHEMA_PASS';
