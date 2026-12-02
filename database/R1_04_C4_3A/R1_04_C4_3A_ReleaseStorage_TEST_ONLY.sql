SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0) <> 1
    THROW 51000, 'M1 TEST LocalDB only.', 1;
IF @@TRANCOUNT <> 0 THROW 51001, 'Fresh session required.', 1;
IF EXISTS (SELECT 1 FROM ops.ProcessingJob WHERE Status IN ('QUEUED','RUNNING'))
    THROW 51002, 'Stop writers and drain jobs first.', 1;
SET XACT_ABORT ON;
IF OBJECT_ID(N'ingest.PoReleaseReview') IS NOT NULL OR OBJECT_ID(N'ingest.PoSiteRelease') IS NOT NULL
 OR OBJECT_ID(N'ingest.LogisticsHandoffBinding') IS NOT NULL OR OBJECT_ID(N'ingest.UQ_Requirement_ReleaseContext') IS NOT NULL
    THROW 51003, 'Release schema already exists or collides. Inspect; do not reapply.', 1;
IF (SELECT compatibility_level FROM sys.databases WHERE database_id=DB_ID()) < 150
    THROW 51004, 'Compatibility level 150 required.', 1;
IF CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation')) <> N'SQL_Latin1_General_CP1_CI_AS'
    THROW 51005, 'Database collation differs from reviewed preflight.', 1;
-- Confirm the reviewed column contracts before changing the schema.
DECLARE @Columns TABLE (TableName sysname, ColumnName sysname, TypeName sysname, Bytes smallint, Nullable bit);
INSERT @Columns VALUES
(N'cfg.ReportingPeriod',N'PeriodId',N'int',4,0),
(N'cfg.Site',N'SiteCode',N'nvarchar',40,0),
(N'sec.AppUser',N'UserId',N'bigint',8,0),
(N'ingest.SubmissionRequirement',N'RequirementId',N'bigint',8,0),
(N'ingest.SubmissionRequirement',N'PeriodId',N'int',4,0),
(N'ingest.SubmissionRequirement',N'SourceCode',N'varchar',40,0),
(N'ingest.SubmissionRequirement',N'ScopeCode',N'varchar',40,0),
(N'ingest.SubmissionRequirement',N'RowVersion',N'timestamp',8,0),
(N'ingest.ImportBatch',N'BatchId',N'bigint',8,0),
(N'ingest.ImportBatch',N'RequirementId',N'bigint',8,0),
(N'ingest.ImportBatch',N'SourceCode',N'varchar',40,0),
(N'ingest.ImportBatch',N'RowVersion',N'timestamp',8,0),
(N'src.PoUpdateLine',N'ProductLine',N'nvarchar',1000,1),
(N'src.LogisticsNkLine',N'HasEec',N'char',1,1);
IF EXISTS (SELECT 1 FROM @Columns e LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID(e.TableName,N'U') AND c.name=e.ColumnName
    WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>e.TypeName OR c.max_length<>e.Bytes OR c.is_nullable<>e.Nullable)
    THROW 51006, 'Reviewed column contract mismatch.', 1;
IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE (is_disabled=1 OR is_not_trusted=1 OR delete_referential_action<>0 OR update_referential_action<>0)
    AND (parent_object_id IN (OBJECT_ID('ingest.ImportBatch'),OBJECT_ID('ingest.SubmissionRequirement'),OBJECT_ID('src.PoUpdateLine'),OBJECT_ID('src.LogisticsNkLine'))
      OR referenced_object_id IN (OBJECT_ID('ingest.ImportBatch'),OBJECT_ID('ingest.SubmissionRequirement'))))
    THROW 51007, 'Unexpected foreign key state.', 1;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('ingest.ImportBatch') AND name='FK_ImportBatch_Requirement' AND is_disabled=0 AND is_not_trusted=0)
    THROW 51008, 'Required source/requirement foreign key missing.', 1;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @Lock int;
    EXEC @Lock=sys.sp_getapplock @Resource=N'FinLog:R1:ReleaseSchema',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
    IF @Lock<0 THROW 51009, 'Migration lock failed.', 1;
    ALTER TABLE ingest.SubmissionRequirement ADD CONSTRAINT UQ_Requirement_ReleaseContext
        UNIQUE (RequirementId,PeriodId,SourceCode,ScopeCode);

    -- Finalized review evidence only. A draft preview is not approval; backend must bind/verify it.
    CREATE TABLE ingest.PoReleaseReview (
        ReviewId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PoReleaseReview PRIMARY KEY,
        RequirementId bigint NOT NULL,
        PeriodId int NOT NULL,
        SourceCode varchar(40) NOT NULL,
        ScopeCode varchar(40) NOT NULL,
        CandidateBatchId bigint NOT NULL,
        PreviousActiveBatchId bigint NULL,
        ActorUserId bigint NOT NULL,
        RequirementVersion binary(8) NOT NULL,
        CandidateVersion binary(8) NOT NULL,
        ActionCode varchar(16) NOT NULL,
        PeriodAndCompleteness bit NOT NULL,
        ControlTotals bit NOT NULL,
        WarningsAndRelease bit NOT NULL,
        WarningCount int NOT NULL,
        WarningsAccepted bit NOT NULL,
        RevisionReason nvarchar(1000) NULL,
        ReviewSnapshotJson nvarchar(max) NOT NULL,
        ControlTotalsJson nvarchar(max) NOT NULL,
        ReviewedAtUtc datetime2(3) NOT NULL,
        CONSTRAINT UQ_PoReleaseReview_Candidate UNIQUE (CandidateBatchId),
        CONSTRAINT UQ_PoReleaseReview_Context UNIQUE (ReviewId,PeriodId,CandidateBatchId,ActionCode),
        CONSTRAINT FK_PoReleaseReview_Requirement FOREIGN KEY (RequirementId,PeriodId,SourceCode,ScopeCode)
            REFERENCES ingest.SubmissionRequirement(RequirementId,PeriodId,SourceCode,ScopeCode),
        CONSTRAINT FK_PoReleaseReview_Candidate FOREIGN KEY (CandidateBatchId,RequirementId)
            REFERENCES ingest.ImportBatch(BatchId,RequirementId),
        CONSTRAINT FK_PoReleaseReview_Previous FOREIGN KEY (PreviousActiveBatchId,RequirementId)
            REFERENCES ingest.ImportBatch(BatchId,RequirementId),
        CONSTRAINT FK_PoReleaseReview_Actor FOREIGN KEY (ActorUserId) REFERENCES sec.AppUser(UserId),
        CONSTRAINT CK_PoReleaseReview_Source CHECK (SourceCode='PO_UPDATED' AND ScopeCode='FINANCE_SHARED'),
        CONSTRAINT CK_PoReleaseReview_Ack CHECK (PeriodAndCompleteness=1 AND ControlTotals=1 AND WarningsAndRelease=1
            AND WarningCount>=0 AND (WarningCount=0 OR WarningsAccepted=1)),
        CONSTRAINT CK_PoReleaseReview_Action CHECK (
            (ActionCode='FIRST_RELEASE' AND PreviousActiveBatchId IS NULL AND RevisionReason IS NULL) OR
            (ActionCode='NO_CHANGE' AND PreviousActiveBatchId IS NOT NULL AND PreviousActiveBatchId<>CandidateBatchId AND RevisionReason IS NULL) OR
            (ActionCode='REVISION' AND PreviousActiveBatchId IS NOT NULL AND PreviousActiveBatchId<>CandidateBatchId AND RevisionReason IS NOT NULL AND LEN(LTRIM(RTRIM(RevisionReason)))>0)),
        CONSTRAINT CK_PoReleaseReview_Json CHECK (ISJSON(ReviewSnapshotJson)=1 AND ISJSON(ControlTotalsJson)=1)
    );

    CREATE TABLE ingest.PoSiteRelease (
        ReleaseId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PoSiteRelease PRIMARY KEY,
        ReviewId bigint NOT NULL,
        PeriodId int NOT NULL,
        SourceBatchId bigint NOT NULL,
        ActionCode varchar(16) NOT NULL,
        SiteCode nvarchar(20) NOT NULL,
        SiteVersion int NOT NULL,
        PreviousReleaseId bigint NULL,
        PreviousSiteVersion int NULL,
        ProfileCode varchar(80) NOT NULL,
        FingerprintVersion varchar(64) NOT NULL,
        ContentFingerprint varbinary(32) NOT NULL,
        [RowCount] int NOT NULL,
        ReleasedAtUtc datetime2(3) NOT NULL,
        CONSTRAINT UQ_PoSiteRelease_Version UNIQUE (PeriodId,SiteCode,SiteVersion),
        CONSTRAINT UQ_PoSiteRelease_ReviewSite UNIQUE (ReviewId,SiteCode),
        CONSTRAINT UQ_PoSiteRelease_Lineage UNIQUE (ReleaseId,PeriodId,SiteCode,SiteVersion),
        CONSTRAINT UQ_PoSiteRelease_Binding UNIQUE (ReleaseId,PeriodId,SiteCode,ContentFingerprint,[RowCount]),
        CONSTRAINT FK_PoSiteRelease_Review FOREIGN KEY (ReviewId,PeriodId,SourceBatchId,ActionCode)
            REFERENCES ingest.PoReleaseReview(ReviewId,PeriodId,CandidateBatchId,ActionCode),
        CONSTRAINT FK_PoSiteRelease_Site FOREIGN KEY (SiteCode) REFERENCES cfg.Site(SiteCode),
        CONSTRAINT FK_PoSiteRelease_Previous FOREIGN KEY (PreviousReleaseId,PeriodId,SiteCode,PreviousSiteVersion)
            REFERENCES ingest.PoSiteRelease(ReleaseId,PeriodId,SiteCode,SiteVersion),
        CONSTRAINT CK_PoSiteRelease_Lineage CHECK (
            (ActionCode='FIRST_RELEASE' AND SiteVersion=1 AND PreviousReleaseId IS NULL AND PreviousSiteVersion IS NULL) OR
            (ActionCode='REVISION' AND SiteVersion>1 AND PreviousReleaseId IS NOT NULL AND PreviousSiteVersion IS NOT NULL AND PreviousSiteVersion=SiteVersion-1)),
        CONSTRAINT CK_PoSiteRelease_Profile CHECK ((SiteCode=N'1000' AND ProfileCode='NK_1000_HEADER1_44_V7') OR
            (SiteCode=N'6000' AND ProfileCode='NK_6000_HEADER1_31_V5')),
        CONSTRAINT CK_PoSiteRelease_Fingerprint CHECK (FingerprintVersion='FINLOG-PO-HANDOFF-CONTENT-V1' AND DATALENGTH(ContentFingerprint)=32 AND [RowCount] BETWEEN 0 AND 10000)
    );

    CREATE TABLE ingest.LogisticsHandoffBinding (
        LogisticsBatchId bigint NOT NULL CONSTRAINT PK_LogisticsHandoffBinding PRIMARY KEY,
        RequirementId bigint NOT NULL,
        PeriodId int NOT NULL,
        SourceCode varchar(40) NOT NULL,
        ScopeCode varchar(40) NOT NULL,
        SiteCode nvarchar(20) NOT NULL,
        ReleaseId bigint NOT NULL,
        ReconciledFingerprint varbinary(32) NOT NULL,
        [RowCount] int NOT NULL,
        ReconciledAtUtc datetime2(3) NOT NULL,
        CONSTRAINT FK_LogisticsHandoffBinding_Batch FOREIGN KEY (LogisticsBatchId,RequirementId)
            REFERENCES ingest.ImportBatch(BatchId,RequirementId),
        CONSTRAINT FK_LogisticsHandoffBinding_Requirement FOREIGN KEY (RequirementId,PeriodId,SourceCode,ScopeCode)
            REFERENCES ingest.SubmissionRequirement(RequirementId,PeriodId,SourceCode,ScopeCode),
        CONSTRAINT FK_LogisticsHandoffBinding_Release FOREIGN KEY (ReleaseId,PeriodId,SiteCode,ReconciledFingerprint,[RowCount])
            REFERENCES ingest.PoSiteRelease(ReleaseId,PeriodId,SiteCode,ContentFingerprint,[RowCount]),
        CONSTRAINT CK_LogisticsHandoffBinding_Site CHECK ((SiteCode=N'1000' AND SourceCode='NK_1000' AND ScopeCode='SITE_1000') OR
            (SiteCode=N'6000' AND SourceCode='NK_6000' AND ScopeCode='SITE_6000')),
        CONSTRAINT CK_LogisticsHandoffBinding_Content CHECK (DATALENGTH(ReconciledFingerprint)=32 AND [RowCount] BETWEEN 1 AND 10000)
    );
    CREATE INDEX IX_LogisticsHandoffBinding_Release ON ingest.LogisticsHandoffBinding(ReleaseId);

    -- Append-only records. Even privileged service code must append a revision, never edit history.
    EXEC(N'CREATE TRIGGER ingest.TR_PoReleaseReview_AppendOnly ON ingest.PoReleaseReview INSTEAD OF UPDATE, DELETE AS
    BEGIN SET NOCOUNT ON; THROW 51101, ''PO release review is append-only.'', 1; END;');
    EXEC(N'CREATE TRIGGER ingest.TR_PoSiteRelease_AppendOnly ON ingest.PoSiteRelease INSTEAD OF UPDATE, DELETE AS
    BEGIN SET NOCOUNT ON; THROW 51102, ''PO site release is append-only.'', 1; END;');
    EXEC(N'CREATE TRIGGER ingest.TR_LogisticsHandoffBinding_AppendOnly ON ingest.LogisticsHandoffBinding INSTEAD OF UPDATE, DELETE AS
    BEGIN SET NOCOUNT ON; THROW 51103, ''Logistics handoff binding is append-only.'', 1; END;');
    COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
SELECT 'R1_04_C4_3A_SCHEMA_APPLIED' AS Result;
