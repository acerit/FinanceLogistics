/* DEV only. Preview first; set @Apply=1 only after checking two legacy policies.
   Existing batch parsing options, active pointers, releases, deadlines and owners are not rewritten. */
SET NOCOUNT ON; SET XACT_ABORT ON;
DECLARE @Apply bit=0;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1 OR @@TRANCOUNT<>0
 THROW 51000,'EXPECTED_DEV_PORTAL_LOCALDB',1;
DECLARE @reference nvarchar(max),@template bigint;
DECLARE @target table(RequirementId bigint PRIMARY KEY,PeriodCode char(7),OldPolicy nvarchar(max),NewPolicy nvarchar(max),ActiveBatchId bigint NULL);
BEGIN TRY
 BEGIN TRAN;
 SELECT @reference=r.PolicySnapshotJson FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
 WHERE p.PeriodCode='2026-01' AND p.Status='OPEN' AND r.SourceCode='PO_UPDATED' AND r.ScopeCode='FINANCE_SHARED';
 SELECT @template=TemplateVersionId FROM cfg.TemplateVersion WHERE SourceCode='PO_UPDATED' AND Status='APPROVED' AND VersionNo=990001 AND JSON_VALUE(DefinitionJson,'$.profile')='PO_FINANCE_XLSX_V2_PRODUCT_LINE';
 IF @template IS NULL OR @reference IS NULL OR ISNULL(JSON_VALUE(@reference,'$.purpose'),'')<>'PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF'
 OR ISNULL(JSON_VALUE(@reference,'$.requiredProfile'),'')<>'PO_FINANCE_XLSX_V2_PRODUCT_LINE' OR ISNULL(JSON_VALUE(@reference,'$.financePoPeriodMode'),'')<>'SELECTED_MONTH'
 OR ISNULL(JSON_VALUE(@reference,'$.ingestionMode'),'')<>'SNAPSHOT' OR ISNULL(JSON_VALUE(@reference,'$.businessPolicySignedOff'),'')<>'false'
 OR ISNULL(JSON_VALUE(@reference,'$.requireExplicitWarningsAcceptance'),'')<>'true' OR ISNULL(JSON_VALUE(@reference,'$.remindersEnabled'),'')<>'false'
 THROW 51000,'REFERENCE_POLICY_NOT_VERIFIED',1;
 SELECT p.PeriodCode,p.Status,r.RequirementId,r.ActiveBatchId,JSON_VALUE(r.PolicySnapshotJson,'$.purpose') AS Purpose,
 JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile') AS RequiredProfile,JSON_VALUE(r.PolicySnapshotJson,'$.financePoPeriodMode') AS PeriodMode,
 CASE WHEN r.RequirementId IS NULL THEN 'MISSING_REQUIREMENT' WHEN p.Status<>'OPEN' THEN 'CLOSED_OR_REVIEW'
 WHEN JSON_VALUE(r.PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF' AND JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile')='PO_FINANCE_XLSX_V2_PRODUCT_LINE'
 AND JSON_VALUE(r.PolicySnapshotJson,'$.financePoPeriodMode')='SELECTED_MONTH' AND JSON_VALUE(r.PolicySnapshotJson,'$.ingestionMode')='SNAPSHOT' AND JSON_VALUE(r.PolicySnapshotJson,'$.businessPolicySignedOff')='false' THEN 'POLICY_OK' ELSE 'REVIEW_POLICY' END AS PolicyStatus
 FROM cfg.ReportingPeriod p LEFT JOIN ingest.SubmissionRequirement r ON r.PeriodId=p.PeriodId AND r.SourceCode='PO_UPDATED' AND r.ScopeCode='FINANCE_SHARED'
 WHERE p.PeriodCode BETWEEN '2026-01' AND '2027-12' ORDER BY p.PeriodCode;
 INSERT @target SELECT r.RequirementId,p.PeriodCode,r.PolicySnapshotJson,
 CASE WHEN r.ActiveBatchId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM ingest.PoReleaseReview v WHERE v.RequirementId=r.RequirementId)
 AND NOT EXISTS(SELECT 1 FROM ingest.PoSiteRelease e WHERE e.PeriodId=p.PeriodId)
 THEN JSON_MODIFY(@reference,'$.legacyBootstrapActiveBatchId',r.ActiveBatchId) ELSE @reference END,r.ActiveBatchId
 FROM ingest.SubmissionRequirement r WITH(UPDLOCK,HOLDLOCK) JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
 WHERE r.SourceCode='PO_UPDATED' AND r.ScopeCode='FINANCE_SHARED' AND p.PeriodCode IN('2026-07','2026-10') AND p.Status='OPEN'
 AND p.StartDate=CONVERT(date,p.PeriodCode+'-01') AND p.EndDateExclusive=DATEADD(month,1,p.StartDate)
 AND r.SubmissionRuleId IS NULL AND ISNULL(JSON_VALUE(r.PolicySnapshotJson,'$.businessPolicySignedOff'),'false')='false'
 AND ISNULL(JSON_VALUE(r.PolicySnapshotJson,'$.remindersEnabled'),'false')='false'
 AND (JSON_VALUE(r.PolicySnapshotJson,'$.purpose') IN('DEV_FINANCE_PO_LAYOUT_CHECK','DEV_PO_PERIODS_EXERCISE') OR r.PolicySnapshotJson=@reference
 OR (JSON_VALUE(r.PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF' AND TRY_CONVERT(bigint,JSON_VALUE(r.PolicySnapshotJson,'$.legacyBootstrapActiveBatchId'))=r.ActiveBatchId));
 SELECT RequirementId,PeriodCode,ActiveBatchId,OldPolicy,NewPolicy FROM @target ORDER BY PeriodCode;
 IF @Apply=0 BEGIN ROLLBACK; PRINT 'M10303_HF3_PO_IMPORT_PREVIEW_ONLY'; RETURN; END;
 IF (SELECT COUNT(*) FROM @target)<>2 THROW 51000,'UNEXPECTED_LEGACY_POLICY_REVIEW_PREVIEW',1;
 IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'QUEUE_NOT_IDLE',1;
 IF EXISTS(SELECT 1 FROM @target t WHERE JSON_VALUE(t.NewPolicy,'$.legacyBootstrapActiveBatchId') IS NOT NULL AND NOT EXISTS(
 SELECT 1 FROM ingest.ImportBatch b WHERE b.BatchId=t.ActiveBatchId AND b.RequirementId=t.RequirementId AND b.SourceCode='PO_UPDATED' AND b.Status='COMMITTED' AND b.Kind='DATA'))
 THROW 51000,'LEGACY_ACTIVE_BATCH_NOT_VERIFIED',1;
 -- Keep all previous action semantics; add only the explicit reviewed legacy transition.
 IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('ingest.PoReleaseReview') AND name='CK_PoReleaseReview_Action' AND is_disabled=0 AND is_not_trusted=0)
 OR NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('ingest.PoSiteRelease') AND name='CK_PoSiteRelease_Lineage' AND is_disabled=0 AND is_not_trusted=0)
 THROW 51000,'EXPECTED_RELEASE_CONSTRAINTS_REQUIRED',1;
 ALTER TABLE ingest.PoReleaseReview DROP CONSTRAINT CK_PoReleaseReview_Action;
 ALTER TABLE ingest.PoReleaseReview WITH CHECK ADD CONSTRAINT CK_PoReleaseReview_Action CHECK (
 (ActionCode='FIRST_RELEASE' AND PreviousActiveBatchId IS NULL AND RevisionReason IS NULL) OR
 (ActionCode='NO_CHANGE' AND PreviousActiveBatchId IS NOT NULL AND PreviousActiveBatchId<>CandidateBatchId AND RevisionReason IS NULL) OR
 (ActionCode IN('REVISION','LEGACY_BOOTSTRAP') AND PreviousActiveBatchId IS NOT NULL AND PreviousActiveBatchId<>CandidateBatchId AND RevisionReason IS NOT NULL AND LEN(LTRIM(RTRIM(RevisionReason)))>0));
 ALTER TABLE ingest.PoSiteRelease DROP CONSTRAINT CK_PoSiteRelease_Lineage;
 ALTER TABLE ingest.PoSiteRelease WITH CHECK ADD CONSTRAINT CK_PoSiteRelease_Lineage CHECK (
 (ActionCode IN('FIRST_RELEASE','LEGACY_BOOTSTRAP') AND SiteVersion=1 AND PreviousReleaseId IS NULL AND PreviousSiteVersion IS NULL) OR
 (ActionCode='REVISION' AND SiteVersion>1 AND PreviousReleaseId IS NOT NULL AND PreviousSiteVersion IS NOT NULL AND PreviousSiteVersion=SiteVersion-1));
 UPDATE r SET PolicySnapshotJson=t.NewPolicy FROM ingest.SubmissionRequirement r JOIN @target t ON t.RequirementId=r.RequirementId WHERE r.PolicySnapshotJson<>t.NewPolicy;
 INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,BeforeJson,AfterJson,Reason)
 SELECT 'SYSTEM','PO_IMPORT_DEV_POLICY_REPAIRED','SubmissionRequirement',CONVERT(nvarchar(200),RequirementId),NEWID(),OldPolicy,NewPolicy,N'DEV monthly policy repair; preserve history and active batch.' FROM @target WHERE OldPolicy<>NewPolicy;
 IF EXISTS(SELECT 1 FROM @target t JOIN ingest.SubmissionRequirement r ON r.RequirementId=t.RequirementId WHERE r.PolicySnapshotJson<>t.NewPolicy OR ISNULL(r.ActiveBatchId,-1)<>ISNULL(t.ActiveBatchId,-1)) THROW 51000,'POSTCONDITION_FAILED',1;
 COMMIT;
 SELECT t.PeriodCode,r.RequirementId,r.ActiveBatchId,JSON_VALUE(r.PolicySnapshotJson,'$.purpose') AS Purpose,JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile') AS Profile,JSON_VALUE(r.PolicySnapshotJson,'$.financePoPeriodMode') AS PeriodMode FROM @target t JOIN ingest.SubmissionRequirement r ON r.RequirementId=t.RequirementId;
 SELECT p.PeriodCode,r.RequirementId,CASE WHEN r.RequirementId IS NULL THEN 'MISSING_REQUIREMENT' WHEN JSON_VALUE(r.PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF' AND JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile')='PO_FINANCE_XLSX_V2_PRODUCT_LINE' AND JSON_VALUE(r.PolicySnapshotJson,'$.financePoPeriodMode')='SELECTED_MONTH' AND JSON_VALUE(r.PolicySnapshotJson,'$.ingestionMode')='SNAPSHOT' AND JSON_VALUE(r.PolicySnapshotJson,'$.businessPolicySignedOff')='false' THEN 'POLICY_OK' ELSE 'REVIEW_POLICY' END AS PolicyStatus FROM cfg.ReportingPeriod p LEFT JOIN ingest.SubmissionRequirement r ON r.PeriodId=p.PeriodId AND r.SourceCode='PO_UPDATED' AND r.ScopeCode='FINANCE_SHARED' WHERE p.PeriodCode BETWEEN '2026-01' AND '2027-12' ORDER BY p.PeriodCode;
 PRINT 'M10303_HF3_PO_IMPORT_POLICY_PASS';
END TRY
BEGIN CATCH IF XACT_STATE()<>0 ROLLBACK; THROW; END CATCH;
