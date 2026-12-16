/* M1.03.02B: activate ONLY the existing DEV foundation and January 2026 requirement.
   Technical test approval, no business sign-off. Stop DEV API/Worker before execution.
   Does not rewrite historical source data, periods, release or bindings. One-time script. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
    THROW 51000,'EXPECTED_DEV_PORTAL_LOCALDB',1;
IF @@TRANCOUNT<>0 THROW 51000,'OPEN_TRANSACTION_NOT_ALLOWED',1;
DECLARE @definition nvarchar(max)=N'{"profile":"PO_EXPORT_XLSX_V1_MONTHLY","schemaVersion":1,"sheet":"EXPORT","headerStart":1,"headerEnd":1,"dataStart":2}';
DECLARE @policy nvarchar(max)=N'{"purpose":"PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF","ingestionMode":"SNAPSHOT","requiredProfile":"PO_EXPORT_XLSX_V1_MONTHLY","maxBytes":10485760,"maxRows":10000,"businessPolicySignedOff":false,"remindersEnabled":false,"requireExplicitWarningsAcceptance":true,"financePeriodMode":"SELECTED_MONTH","allowCachedAmountFormulas":false}';
DECLARE @period int,@owner bigint,@approver bigint,@template bigint,@requirement bigint,@lock int;
BEGIN TRY
    BEGIN TRANSACTION;
    EXEC @lock=sys.sp_getapplock @Resource=N'M10302B.PoExport.Dev',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=15000;
    IF @lock<0 THROW 51000,'SEED_LOCK_UNAVAILABLE',1;
    IF OBJECT_ID(N'src.PoExportLine',N'U') IS NULL THROW 51000,'FOUNDATION_REQUIRED',1;
    IF NOT EXISTS(SELECT 1 FROM cfg.SourceType s JOIN cfg.SourceScope sc ON sc.SourceCode=s.SourceCode
        WHERE s.SourceCode='PO_EXPORT' AND s.SourceName=N'PO_EXPORT' AND s.OwnerRoleCode='FINANCE' AND s.IsActive=0 AND sc.ScopeCode='FINANCE_SHARED')
        THROW 51000,'EXPECTED_INACTIVE_PO_EXPORT',1;
    IF (SELECT COUNT(*) FROM cfg.SourceScope WHERE SourceCode='PO_EXPORT')<>1
        OR (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1 AND OwnerRoleCode='FINANCE')<>6
        OR (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1 AND OwnerRoleCode='LOGISTICS')<>9
        THROW 51000,'UNEXPECTED_CATALOG_BASELINE',1;
    IF NOT EXISTS(SELECT 1 FROM cfg.SourceType WHERE SourceCode='PO_UPDATED' AND SourceName=N'PO_IMPORT' AND IsActive=1)
        THROW 51000,'PO_IMPORT_BASELINE_REQUIRED',1;
    IF (SELECT COUNT(*) FROM cfg.ScopeSite WHERE ScopeCode='FINANCE_SHARED')<>2
        OR (SELECT COUNT(*) FROM cfg.ScopeSite ss JOIN cfg.Site s ON s.SiteCode=ss.SiteCode WHERE ss.ScopeCode='FINANCE_SHARED' AND s.IsActive=1 AND ss.SiteCode IN('1000','6000'))<>2
        THROW 51000,'FINANCE_SCOPE_INVALID',1;
    IF EXISTS(SELECT 1 FROM cfg.TemplateVersion WHERE SourceCode='PO_EXPORT') OR EXISTS(SELECT 1 FROM ingest.SubmissionRequirement WHERE SourceCode='PO_EXPORT')
        OR EXISTS(SELECT 1 FROM ingest.ImportBatch WHERE SourceCode='PO_EXPORT') OR EXISTS(SELECT 1 FROM src.PoExportLine)
        THROW 51000,'PO_EXPORT_ALREADY_CONFIGURED_REVIEW_DO_NOT_RESEED',1;
    IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'QUEUE_NOT_IDLE',1;
    IF EXISTS(SELECT 1 FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1)
       OR EXISTS(SELECT 1 FROM sys.check_constraints WHERE is_disabled=1 OR is_not_trusted=1)
        THROW 51000,'CONSTRAINT_HEALTH_FAILED',1;
    IF (SELECT COUNT(*) FROM sys.triggers WHERE is_disabled=0 AND name IN('TR_PoReleaseReview_AppendOnly','TR_PoSiteRelease_AppendOnly','TR_LogisticsHandoffBinding_AppendOnly'))<>3
        THROW 51000,'APPEND_ONLY_BASELINE_REQUIRED',1;
    SELECT @period=PeriodId FROM cfg.ReportingPeriod WITH(UPDLOCK,HOLDLOCK) WHERE PeriodCode='2026-01' AND Status='OPEN' AND StartDate='20260101' AND EndDateExclusive='20260201';
    IF @period IS NULL THROW 51000,'JANUARY_OPEN_PERIOD_REQUIRED',1;
    -- Inherit the existing DEV assignment, never create a user or grant a role.
    SELECT @owner=ResponsibleUserId FROM ingest.SubmissionRequirement WHERE PeriodId=@period AND SourceCode='AP_REPORT' AND ScopeCode='FINANCE_SHARED' AND SubmissionRuleId IS NULL AND TimeZoneId='Asia/Ho_Chi_Minh' AND IsRequired=1 AND JSON_VALUE(PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF';
    SELECT @approver=ApprovedByUserId FROM cfg.TemplateVersion WHERE SourceCode='AP_REPORT' AND VersionNo=990001 AND Status='APPROVED';
    IF @owner IS NULL OR @approver IS NULL OR @owner<>1 OR @approver<>1 THROW 51000,'DEV_PREFLIGHT_ASSIGNMENT_CHANGED',1;
    IF NOT EXISTS(SELECT 1 FROM sec.AppUser u JOIN sec.UserRole r ON r.UserId=u.UserId WHERE u.UserId=@owner AND u.IsActive=1 AND r.RoleCode='FINANCE')
       OR EXISTS(SELECT 1 FROM sec.UserRole WHERE UserId=@owner AND RoleCode='LOGISTICS')
        THROW 51000,'DEV_FINANCE_OWNER_REQUIRED',1;
    INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc)
        VALUES('PO_EXPORT',990001,'APPROVED',@definition,@approver,SYSUTCDATETIME());
    SET @template=CONVERT(bigint,SCOPE_IDENTITY());
    INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,SubmissionRuleId,ResponsibleUserId,DueAtUtc,TimeZoneId,IsRequired,PolicySnapshotJson)
        VALUES(@period,'PO_EXPORT','FINANCE_SHARED',NULL,@owner,NULL,'Asia/Ho_Chi_Minh',1,@policy);
    SET @requirement=CONVERT(bigint,SCOPE_IDENTITY());
    UPDATE cfg.SourceType SET IsActive=1 WHERE SourceCode='PO_EXPORT' AND IsActive=0;
    IF @@ROWCOUNT<>1 THROW 51000,'ACTIVATION_FAILED',1;
    INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,AfterJson,Reason)
        VALUES('SYSTEM','PO_EXPORT_DEV_TEMPLATE_SEEDED','TemplateVersion',CONVERT(nvarchar(200),@template),NEWID(),@definition,N'DEV technical validation only.'),
              ('SYSTEM','PO_EXPORT_DEV_REQUIREMENT_SEEDED','SubmissionRequirement',CONVERT(nvarchar(200),@requirement),NEWID(),@policy,N'January DEV only, no business sign-off.'),
              ('SYSTEM','PO_EXPORT_DEV_ACTIVATED','SourceType',N'PO_EXPORT',NEWID(),N'{"isActive":true}',N'DEV backend integration only.');
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
SELECT SourceCode,SourceName,OwnerRoleCode,IsActive FROM cfg.SourceType WHERE SourceCode IN('PO_UPDATED','PO_EXPORT');
SELECT TemplateVersionId,SourceCode,VersionNo,Status FROM cfg.TemplateVersion WHERE SourceCode='PO_EXPORT';
SELECT p.PeriodCode,r.RequirementId,r.SourceCode,r.ScopeCode,r.ActiveBatchId,r.ResponsibleUserId FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId WHERE r.SourceCode='PO_EXPORT';
SELECT OwnerRoleCode,COUNT(*) AS ActiveSources FROM cfg.SourceType WHERE IsActive=1 GROUP BY OwnerRoleCode;
PRINT 'M10302B_DEV_ACTIVATION_PASS_JANUARY_ONLY';
