/* DEV only: complete the 24 existing monthly PO_EXPORT requirements.
   Stop DEV API/Worker first. Do not change January or other source history.
   Technical test policy only; no business sign-off, deadlines or reminders. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
    THROW 51000,'EXPECTED_DEV_PORTAL_LOCALDB',1;
IF @@TRANCOUNT<>0 THROW 51000,'OPEN_TRANSACTION_NOT_ALLOWED',1;
DECLARE @lock int,@jan bigint,@active bigint,@template bigint,@owner bigint,@policy nvarchar(max);
DECLARE @expectedPolicy nvarchar(max)=N'{"purpose":"PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF","ingestionMode":"SNAPSHOT","requiredProfile":"PO_EXPORT_XLSX_V1_MONTHLY","maxBytes":10485760,"maxRows":10000,"businessPolicySignedOff":false,"remindersEnabled":false,"requireExplicitWarningsAcceptance":true,"financePeriodMode":"SELECTED_MONTH","allowCachedAmountFormulas":false}';
DECLARE @created table(RequirementId bigint NOT NULL,PeriodId int NOT NULL);
BEGIN TRY
    BEGIN TRANSACTION;
    EXEC @lock=sys.sp_getapplock @Resource=N'M10302B.PoExport.Dev',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=15000;
    IF @lock<0 THROW 51000,'SEED_LOCK_UNAVAILABLE',1;
    IF OBJECT_ID(N'src.PoExportLine',N'U') IS NULL THROW 51000,'FOUNDATION_REQUIRED',1;
    IF NOT EXISTS(SELECT 1 FROM cfg.SourceType WHERE SourceCode='PO_EXPORT' AND SourceName=N'PO_EXPORT' AND OwnerRoleCode='FINANCE' AND IsActive=1)
        OR NOT EXISTS(SELECT 1 FROM cfg.SourceType WHERE SourceCode='PO_UPDATED' AND SourceName=N'PO_IMPORT' AND IsActive=1)
        OR (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1 AND OwnerRoleCode='FINANCE')<>7
        OR (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1 AND OwnerRoleCode='LOGISTICS')<>9
        OR (SELECT COUNT(*) FROM cfg.SourceScope WHERE SourceCode='PO_EXPORT')<>1
        OR NOT EXISTS(SELECT 1 FROM cfg.SourceScope WHERE SourceCode='PO_EXPORT' AND ScopeCode='FINANCE_SHARED')
        THROW 51000,'B_CATALOG_REQUIRED',1;
    IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'QUEUE_NOT_IDLE',1;
    IF EXISTS(SELECT 1 FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1)
        OR EXISTS(SELECT 1 FROM sys.check_constraints WHERE is_disabled=1 OR is_not_trusted=1)
        THROW 51000,'CONSTRAINT_HEALTH_FAILED',1;
    IF (SELECT COUNT(*) FROM cfg.ReportingPeriod WHERE PeriodCode BETWEEN '2026-01' AND '2027-12' AND Status='OPEN'
        AND StartDate>=CONVERT(date,'20260101') AND StartDate<CONVERT(date,'20280101') AND DAY(StartDate)=1
        AND PeriodCode=CONVERT(char(7),StartDate,126) AND EndDateExclusive=DATEADD(month,1,StartDate))<>24
        THROW 51000,'EXPECTED_24_OPEN_MONTHS',1;
    SELECT @template=TemplateVersionId FROM cfg.TemplateVersion WHERE SourceCode='PO_EXPORT' AND VersionNo=990001 AND Status='APPROVED'
        AND JSON_VALUE(DefinitionJson,'$.profile')='PO_EXPORT_XLSX_V1_MONTHLY' AND JSON_VALUE(DefinitionJson,'$.sheet')='EXPORT';
    IF @template IS NULL THROW 51000,'B_TEMPLATE_REQUIRED',1;
    SELECT @jan=r.RequirementId,@active=r.ActiveBatchId,@owner=r.ResponsibleUserId,@policy=r.PolicySnapshotJson
    FROM ingest.SubmissionRequirement r WITH(UPDLOCK,HOLDLOCK) JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
    WHERE r.SourceCode='PO_EXPORT' AND r.ScopeCode='FINANCE_SHARED' AND p.PeriodCode='2026-01'
        AND r.IsRequired=1 AND r.TimeZoneId='Asia/Ho_Chi_Minh' AND r.SubmissionRuleId IS NULL AND r.DueAtUtc IS NULL;
    IF @jan IS NULL OR @active IS NULL OR @owner IS NULL OR @policy IS NULL OR @policy<>@expectedPolicy
        THROW 51000,'B_JANUARY_POLICY_REQUIRED',1;
    IF NOT EXISTS(SELECT 1 FROM ingest.ImportBatch WHERE BatchId=@active AND RequirementId=@jan AND SourceCode='PO_EXPORT'
        AND TemplateVersionId=@template AND Status='COMMITTED' AND ErrorCount=0 AND TotalRows>0)
        THROW 51000,'B_COMMITTED_SAMPLE_REQUIRED',1;
    IF NOT EXISTS(SELECT 1 FROM sec.AppUser u JOIN sec.UserRole r ON r.UserId=u.UserId WHERE u.UserId=@owner AND u.IsActive=1 AND r.RoleCode='FINANCE')
        OR EXISTS(SELECT 1 FROM sec.UserRole WHERE UserId=@owner AND RoleCode='LOGISTICS')
        THROW 51000,'DEV_FINANCE_OWNER_REQUIRED',1;
    IF (SELECT COUNT(*) FROM ingest.SubmissionRequirement WHERE SourceCode='PO_EXPORT')<>1
        THROW 51000,'EXPECTED_JANUARY_ONLY_DO_NOT_RESEED',1;
    INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,SubmissionRuleId,ResponsibleUserId,DueAtUtc,TimeZoneId,IsRequired,PolicySnapshotJson)
        OUTPUT inserted.RequirementId,inserted.PeriodId INTO @created
        SELECT p.PeriodId,'PO_EXPORT','FINANCE_SHARED',NULL,@owner,NULL,'Asia/Ho_Chi_Minh',1,@policy
        FROM cfg.ReportingPeriod p WHERE p.PeriodCode BETWEEN '2026-02' AND '2027-12' AND p.Status='OPEN';
    IF @@ROWCOUNT<>23 THROW 51000,'EXPECTED_23_NEW_REQUIREMENTS',1;
    INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,AfterJson,Reason)
        SELECT 'SYSTEM','PO_EXPORT_DEV_REQUIREMENT_SEEDED','SubmissionRequirement',CONVERT(nvarchar(200),RequirementId),NEWID(),@policy,N'DEV period coverage only, no business sign-off.' FROM @created;
    IF (SELECT COUNT(*) FROM ingest.SubmissionRequirement WHERE SourceCode='PO_EXPORT' AND ScopeCode='FINANCE_SHARED')<>24
        OR EXISTS(SELECT 1 FROM ingest.SubmissionRequirement r JOIN @created c ON c.RequirementId=r.RequirementId WHERE r.ActiveBatchId IS NOT NULL)
        OR NOT EXISTS(SELECT 1 FROM ingest.SubmissionRequirement WHERE RequirementId=@jan AND ActiveBatchId=@active)
        THROW 51000,'PERIOD_POSTCONDITION_FAILED',1;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
SELECT p.PeriodCode,r.RequirementId,r.ActiveBatchId,r.ResponsibleUserId FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId WHERE r.SourceCode='PO_EXPORT' ORDER BY p.PeriodCode;
SELECT COUNT(*) AS TotalRequirements,COUNT(ActiveBatchId) AS ActiveRequirements FROM ingest.SubmissionRequirement WHERE SourceCode='PO_EXPORT';
PRINT 'M10302C_DEV_PERIODS_PASS_24';
