-- M10305 UAT upgrade candidate. Preview is read-only; Apply only after backup and dedicated app stop.
-- Reuses the current UAT month and identities; no DEV data or user credentials.
SET NOCOUNT ON; SET XACT_ABORT ON; SET LOCK_TIMEOUT 10000;
DECLARE @Apply bit=0;
IF DB_NAME()<>N'FinanceLogistics_UAT' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),1)<>0
 OR ISNULL(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),N'')<>N'VNSGNWAPP1\SQLSERVER'
 OR ISNULL(CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),0)<>14 OR @@TRANCOUNT<>0
 THROW 51000,'WRONG_UAT_TARGET',1;
IF NOT EXISTS(SELECT 1 FROM cfg.UatDeployment WHERE DeploymentId=1 AND ReleaseMarker=N'FINLOG_SERVER_UAT_RC01' AND SqlServerName=N'VNSGNWAPP1\SQLSERVER')
 OR NOT EXISTS(SELECT 1 FROM sys.databases WHERE database_id=DB_ID() AND compatibility_level=140)
 THROW 51000,'UAT_MARKER_REQUIRED',1;
IF EXISTS(SELECT 1 FROM sec.LocalTestCredential) OR EXISTS(SELECT 1 FROM sec.AppUser WHERE WindowsSid LIKE N'LOCALTEST:%')
 THROW 51000,'LOCAL_TEST_ACCOUNT_FORBIDDEN',1;
DECLARE @period int,@month char(7),@owner bigint,@approver bigint,@template bigint,@req bigint;
DECLARE @profile nvarchar(max)=N'{"profile":"PO_EXPORT_XLSX_V1_MONTHLY","schemaVersion":1,"sheet":"EXPORT","headerStart":1,"headerEnd":1,"dataStart":2}';
DECLARE @policy nvarchar(max)=N'{"purpose":"SERVER_UAT_ONLY_NOT_BUSINESS_SIGNOFF","ingestionMode":"SNAPSHOT","requiredProfile":"PO_EXPORT_XLSX_V1_MONTHLY","maxBytes":10485760,"maxRows":10000,"businessPolicySignedOff":false,"remindersEnabled":false,"requireExplicitWarningsAcceptance":true,"financePeriodMode":"SELECTED_MONTH","allowCachedAmountFormulas":false}';
DECLARE @xk table(RequirementId bigint PRIMARY KEY,SourceCode varchar(40),OldPolicy nvarchar(max),NewPolicy nvarchar(max),ActiveBatchId bigint NULL);
DECLARE @before table(RequirementId bigint PRIMARY KEY,ActiveBatchId bigint NULL);
BEGIN TRY
 BEGIN TRANSACTION;
 IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'QUEUE_NOT_IDLE',1;
 IF OBJECT_ID(N'src.PoExportLine') IS NOT NULL OR OBJECT_ID(N'ingest.PoExportSiteRelease') IS NOT NULL
 OR EXISTS(SELECT 1 FROM cfg.SourceType WHERE SourceCode IN('PO_EXPORT','PO_IMPORT'))
 OR EXISTS(SELECT 1 FROM cfg.TemplateVersion WHERE SourceCode IN('XK_1000','XK_6000') AND VersionNo=990002)
 THROW 51000,'UPGRADE_ALREADY_OR_PARTLY_APPLIED',1;
 IF (SELECT COUNT(*) FROM cfg.SourceType WHERE OwnerRoleCode='FINANCE' AND IsActive=1)<>6
 OR (SELECT COUNT(*) FROM cfg.SourceType WHERE OwnerRoleCode='LOGISTICS' AND IsActive=1)<>9
 THROW 51000,'EXPECTED_15_ACTIVE_SOURCES',1;
 IF NOT EXISTS(SELECT 1 FROM cfg.SourceType s JOIN cfg.SourceScope sc ON sc.SourceCode=s.SourceCode WHERE s.SourceCode='PO_UPDATED' AND s.SourceName IN(N'PO_UPDATED',N'PO_IMPORT') AND s.IsActive=1 AND s.OwnerRoleCode='FINANCE' AND sc.ScopeCode='FINANCE_SHARED') THROW 51000,'PO_IMPORT_BASELINE_REQUIRED',1;
 IF (SELECT COUNT(*) FROM cfg.ScopeSite WHERE ScopeCode='FINANCE_SHARED')<>2 OR (SELECT COUNT(*) FROM cfg.ScopeSite WHERE ScopeCode='FINANCE_SHARED' AND SiteCode IN('1000','6000'))<>2 THROW 51000,'FINANCE_SCOPE_INVALID',1;
 IF (SELECT COUNT(*) FROM ingest.SubmissionRequirement)<>15 OR (SELECT COUNT(DISTINCT PeriodId) FROM ingest.SubmissionRequirement)<>1 THROW 51000,'EXPECTED_ONE_EXISTING_UAT_REQUIREMENT_SET',1;
 SELECT @period=MIN(PeriodId) FROM ingest.SubmissionRequirement;
 SELECT @month=PeriodCode FROM cfg.ReportingPeriod WHERE PeriodId=@period AND Status='OPEN' AND DAY(StartDate)=1 AND EndDateExclusive=DATEADD(month,1,StartDate) AND PeriodCode=CONVERT(char(7),StartDate,126);
 IF @month IS NULL THROW 51000,'EXISTING_MONTH_NOT_OPEN',1;
 IF EXISTS(SELECT 1 FROM ingest.SubmissionRequirement WHERE ISNULL(JSON_VALUE(PolicySnapshotJson,'$.purpose'),'')<>'SERVER_UAT_ONLY_NOT_BUSINESS_SIGNOFF' OR ISNULL(JSON_VALUE(PolicySnapshotJson,'$.businessPolicySignedOff'),'')<>'false') THROW 51000,'UAT_POLICY_BASELINE_REQUIRED',1;
 IF EXISTS(SELECT 1 FROM ingest.SubmissionRequirement r WHERE r.SourceCode='PO_UPDATED' AND r.ActiveBatchId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM ingest.PoReleaseReview v WHERE v.RequirementId=r.RequirementId AND v.CandidateBatchId=r.ActiveBatchId)) THROW 51000,'LEGACY_IMPORT_REVIEW_REQUIRED',1;
 IF EXISTS(SELECT 1 FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1) OR EXISTS(SELECT 1 FROM sys.check_constraints WHERE is_disabled=1 OR is_not_trusted=1) THROW 51000,'CONSTRAINT_HEALTH_FAILED',1;
 IF (SELECT COUNT(*) FROM sys.triggers WHERE is_disabled=0 AND name IN('TR_PoReleaseReview_AppendOnly','TR_PoSiteRelease_AppendOnly','TR_LogisticsHandoffBinding_AppendOnly'))<>3 THROW 51000,'APPEND_ONLY_BASELINE_REQUIRED',1;
 SELECT @owner=ResponsibleUserId FROM ingest.SubmissionRequirement WHERE PeriodId=@period AND SourceCode='AP_REPORT' AND ScopeCode='FINANCE_SHARED' AND SubmissionRuleId IS NULL AND TimeZoneId='Asia/Ho_Chi_Minh' AND IsRequired=1 AND JSON_VALUE(PolicySnapshotJson,'$.financePeriodMode')='SELECTED_MONTH';
 IF @@ROWCOUNT<>1 THROW 51000,'FINANCE_REQUIREMENT_BASELINE_REQUIRED',1;
 SELECT @approver=t.ApprovedByUserId FROM cfg.TemplateVersion t JOIN sec.AppUser u ON u.UserId=t.ApprovedByUserId AND u.IsActive=1 WHERE t.SourceCode='PO_UPDATED' AND t.VersionNo=990001 AND t.Status='APPROVED' AND JSON_VALUE(t.DefinitionJson,'$.profile')='PO_FINANCE_XLSX_V2_PRODUCT_LINE';
 IF @approver IS NULL THROW 51000,'EXISTING_TEMPLATE_APPROVER_REQUIRED',1;
 IF @owner IS NOT NULL AND NOT EXISTS(SELECT 1 FROM sec.AppUser WHERE UserId=@owner AND IsActive=1) THROW 51000,'OWNER_NOT_ACTIVE',1;
 IF (SELECT COUNT(*) FROM cfg.TemplateVersion t JOIN sec.AppUser u ON u.UserId=t.ApprovedByUserId AND u.IsActive=1 WHERE t.SourceCode IN('XK_1000','XK_6000') AND t.VersionNo=990001 AND t.Status='APPROVED' AND JSON_VALUE(t.DefinitionJson,'$.profile')=t.SourceCode+'_HEADER1_V6_MONTHLY')<>2 THROW 51000,'EXPECTED_V6_TEMPLATES',1;
 INSERT @xk SELECT r.RequirementId,r.SourceCode,r.PolicySnapshotJson,JSON_MODIFY(JSON_MODIFY(r.PolicySnapshotJson,'$.requiredProfile',r.SourceCode+'_HEADER1_V7_CONTROLLED'),'$.allowCachedAmountFormulas',CONVERT(bit,0)),r.ActiveBatchId
 FROM ingest.SubmissionRequirement r WHERE r.PeriodId=@period AND r.SourceCode IN('XK_1000','XK_6000') AND r.ScopeCode='SITE_'+RIGHT(r.SourceCode,4) AND r.SubmissionRuleId IS NULL
 AND JSON_VALUE(r.PolicySnapshotJson,'$.ingestionMode')='SNAPSHOT' AND JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile')=r.SourceCode+'_HEADER1_V6_MONTHLY' AND JSON_VALUE(r.PolicySnapshotJson,'$.logisticsPeriodMode')='SELECTED_MONTH' AND JSON_VALUE(r.PolicySnapshotJson,'$.coverageProperty')='CreatedDate' AND JSON_VALUE(r.PolicySnapshotJson,'$.dateTextCentury')='2000';
 IF (SELECT COUNT(*) FROM @xk)<>2 THROW 51000,'EXPECTED_TWO_COMPATIBLE_XK_REQUIREMENTS',1;
 IF NOT EXISTS(SELECT 1 FROM sys.database_role_members WHERE role_principal_id=DATABASE_PRINCIPAL_ID(N'fl_uat_api') AND member_principal_id=DATABASE_PRINCIPAL_ID(N'finlog_uat_api')) OR NOT EXISTS(SELECT 1 FROM sys.database_role_members WHERE role_principal_id=DATABASE_PRINCIPAL_ID(N'fl_uat_worker') AND member_principal_id=DATABASE_PRINCIPAL_ID(N'finlog_uat_worker')) THROW 51000,'EXISTING_RUNTIME_ROLES_REQUIRED',1;
 INSERT @before SELECT RequirementId,ActiveBatchId FROM ingest.SubmissionRequirement;
 SELECT @month AS ExistingUatMonth,@period AS PeriodId,@owner AS ExistingFinanceOwner,@approver AS ExistingApprover,15 AS CurrentRequirements,16 AS ExpectedRequirements;
 SELECT * FROM @xk ORDER BY SourceCode;
 IF @Apply=0 BEGIN ROLLBACK; PRINT 'M10305_UAT_SCHEMA_PREVIEW_PASS'; RETURN; END;
 -- Apply only to the dedicated UAT DB; historical data and import release constraints are unchanged.
 UPDATE cfg.SourceType SET SourceName=N'PO_IMPORT' WHERE SourceCode='PO_UPDATED';
 INSERT cfg.SourceType(SourceCode,SourceName,OwnerRoleCode,IsActive) VALUES('PO_EXPORT',N'PO_EXPORT','FINANCE',1);
 INSERT cfg.SourceScope(SourceCode,ScopeCode) VALUES('PO_EXPORT','FINANCE_SHARED');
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
 INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc) VALUES('PO_EXPORT',990001,'APPROVED',@profile,@approver,SYSUTCDATETIME());
 SET @template=CONVERT(bigint,SCOPE_IDENTITY());
 INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,SubmissionRuleId,ResponsibleUserId,DueAtUtc,TimeZoneId,IsRequired,PolicySnapshotJson) VALUES(@period,'PO_EXPORT','FINANCE_SHARED',NULL,@owner,NULL,'Asia/Ho_Chi_Minh',1,@policy);
 SET @req=CONVERT(bigint,SCOPE_IDENTITY());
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
 INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc)
 SELECT SourceCode,990002,'APPROVED',CONCAT(N'{"profile":"',SourceCode,N'_HEADER1_V7_CONTROLLED","schemaVersion":7,"sheet":"EXPORT_',RIGHT(SourceCode,4),N'","headerRow":1,"headerPolicy":"EXACT_NAMES","formulaPolicy":"LITERAL_ONLY"}'),ApprovedByUserId,SYSUTCDATETIME()
 FROM cfg.TemplateVersion WHERE SourceCode IN('XK_1000','XK_6000') AND VersionNo=990001 AND Status='APPROVED';
 UPDATE r SET PolicySnapshotJson=x.NewPolicy FROM ingest.SubmissionRequirement r JOIN @xk x ON x.RequirementId=r.RequirementId;
 IF @@ROWCOUNT<>2 THROW 51000,'XK_UPDATE_COUNT_MISMATCH',1;
 INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,BeforeJson,AfterJson,Reason)
 SELECT 'SYSTEM','EXPORT_V7_UAT_POLICY_SEEDED','SubmissionRequirement',CONVERT(nvarchar(200),RequirementId),NEWID(),OldPolicy,NewPolicy,N'UAT technical upgrade; not business sign-off.' FROM @xk;
 INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,AfterJson,Reason)
 VALUES('SYSTEM','PO_EXPORT_UAT_REQUIREMENT_SEEDED','SubmissionRequirement',CONVERT(nvarchar(200),@req),NEWID(),@policy,N'UAT technical upgrade; not business sign-off.'),('SYSTEM','PO_EXPORT_UAT_TEMPLATE_SEEDED','TemplateVersion',CONVERT(nvarchar(200),@template),NEWID(),@profile,N'UAT technical upgrade; not business sign-off.');
 -- Existing roles retain their current rights. Add READ only for new objects; do not activate business writes.
 GRANT SELECT ON OBJECT::src.PoExportLine TO [fl_uat_api],[fl_uat_worker];
 GRANT SELECT ON OBJECT::ingest.PoExportSiteRelease TO [fl_uat_api],[fl_uat_worker];
 IF (SELECT COUNT(*) FROM ingest.SubmissionRequirement)<>16 OR EXISTS(SELECT 1 FROM @before b LEFT JOIN ingest.SubmissionRequirement r ON r.RequirementId=b.RequirementId WHERE r.RequirementId IS NULL OR ISNULL(r.ActiveBatchId,-1)<>ISNULL(b.ActiveBatchId,-1)) THROW 51000,'REQUIREMENT_POINTER_CHANGED',1;
 IF (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1)<>16 OR (SELECT COUNT(*) FROM src.PoExportLine)<>0 OR (SELECT COUNT(*) FROM ingest.PoExportSiteRelease)<>0 THROW 51000,'UPGRADE_POSTCONDITION_FAILED',1;
 IF EXISTS(SELECT 1 FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1) OR EXISTS(SELECT 1 FROM sys.check_constraints WHERE is_disabled=1 OR is_not_trusted=1) THROW 51000,'POST_CONSTRAINT_HEALTH_FAILED',1;
 COMMIT TRANSACTION;
 SELECT @month AS UatMonth,@req AS PoExportRequirementId,@template AS PoExportTemplateVersionId;
 SELECT SourceCode,VersionNo,Status,JSON_VALUE(DefinitionJson,'$.profile') AS Profile FROM cfg.TemplateVersion WHERE SourceCode IN('PO_EXPORT','XK_1000','XK_6000') ORDER BY SourceCode,VersionNo;
 SELECT OwnerRoleCode,COUNT(*) AS ActiveSources FROM cfg.SourceType WHERE IsActive=1 GROUP BY OwnerRoleCode;
 PRINT 'M10305_UAT_SCHEMA_PASS_LOCKED';
END TRY
BEGIN CATCH IF XACT_STATE()<>0 ROLLBACK TRANSACTION; THROW; END CATCH;
