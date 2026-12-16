/* DEV only. New V7 controlled Export profile; old V6 templates, frozen batch options and data preserved.
   Stop DEV API/Worker. If any period differs from the expected DEV V6 policy, rollback and review. */
SET NOCOUNT ON; SET XACT_ABORT ON;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1 OR @@TRANCOUNT<>0
 THROW 51000,'EXPECTED_DEV_PORTAL_LOCALDB',1;
DECLARE @target table(RequirementId bigint PRIMARY KEY,SourceCode varchar(40),OldPolicy nvarchar(max),NewPolicy nvarchar(max),ActiveBatchId bigint NULL);
DECLARE @templates table(SourceCode varchar(40),DefinitionJson nvarchar(max),OwnerId bigint);
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID(N'ingest.PoExportSiteRelease',N'U') IS NULL THROW 51000,'EXPORT_HANDOFF_REQUIRED',1;
 IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'QUEUE_NOT_IDLE',1;
 IF EXISTS(SELECT 1 FROM cfg.TemplateVersion WHERE SourceCode IN('XK_1000','XK_6000') AND VersionNo=990002) THROW 51000,'V7_ALREADY_EXISTS_DO_NOT_RESEED',1;
 INSERT @templates SELECT t.SourceCode,CONCAT(N'{"profile":"',t.SourceCode,N'_HEADER1_V7_CONTROLLED","schemaVersion":7,"sheet":"EXPORT_',RIGHT(t.SourceCode,4),N'","headerRow":1,"headerPolicy":"EXACT_NAMES","formulaPolicy":"LITERAL_ONLY"}'),t.ApprovedByUserId
 FROM cfg.TemplateVersion t JOIN sec.AppUser u ON u.UserId=t.ApprovedByUserId AND u.IsActive=1
 WHERE t.SourceCode IN('XK_1000','XK_6000') AND t.Status='APPROVED' AND t.VersionNo=990001 AND JSON_VALUE(t.DefinitionJson,'$.profile')=t.SourceCode+'_HEADER1_V6_MONTHLY';
 IF (SELECT COUNT(*) FROM @templates)<>2 THROW 51000,'EXPECTED_V6_TEMPLATES',1;
 INSERT @target SELECT r.RequirementId,r.SourceCode,r.PolicySnapshotJson,
 JSON_MODIFY(JSON_MODIFY(r.PolicySnapshotJson,'$.requiredProfile',r.SourceCode+'_HEADER1_V7_CONTROLLED'),'$.allowCachedAmountFormulas',CONVERT(bit,0)),r.ActiveBatchId
 FROM ingest.SubmissionRequirement r WITH(UPDLOCK,HOLDLOCK) JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
 WHERE r.SourceCode IN('XK_1000','XK_6000') AND r.ScopeCode='SITE_'+RIGHT(r.SourceCode,4)
 AND p.PeriodCode BETWEEN '2026-01' AND '2027-12' AND p.Status='OPEN' AND p.PeriodCode=CONVERT(char(7),p.StartDate,126) AND DAY(p.StartDate)=1 AND p.EndDateExclusive=DATEADD(month,1,p.StartDate)
 AND r.SubmissionRuleId IS NULL AND JSON_VALUE(r.PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF'
 AND JSON_VALUE(r.PolicySnapshotJson,'$.businessPolicySignedOff')='false' AND JSON_VALUE(r.PolicySnapshotJson,'$.ingestionMode')='SNAPSHOT'
 AND JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile')=r.SourceCode+'_HEADER1_V6_MONTHLY'
 AND JSON_VALUE(r.PolicySnapshotJson,'$.logisticsPeriodMode')='SELECTED_MONTH' AND JSON_VALUE(r.PolicySnapshotJson,'$.coverageProperty')='CreatedDate' AND JSON_VALUE(r.PolicySnapshotJson,'$.dateTextCentury')='2000';
 IF (SELECT COUNT(*) FROM @target WHERE SourceCode='XK_1000')<>24 OR (SELECT COUNT(*) FROM @target WHERE SourceCode='XK_6000')<>24
 BEGIN
 SELECT p.PeriodCode,r.SourceCode,r.RequirementId,r.PolicySnapshotJson FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId WHERE r.SourceCode IN('XK_1000','XK_6000') AND NOT EXISTS(SELECT 1 FROM @target t WHERE t.RequirementId=r.RequirementId) ORDER BY p.PeriodCode,r.SourceCode;
 THROW 51000,'EXPECTED_48_COMPATIBLE_XK_REQUIREMENTS',1;
 END;
 INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc)
 SELECT SourceCode,990002,'APPROVED',DefinitionJson,OwnerId,SYSUTCDATETIME() FROM @templates;
 INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,AfterJson,Reason)
 SELECT 'SYSTEM','EXPORT_V7_DEV_TEMPLATE_SEEDED','TemplateVersion',CONVERT(nvarchar(200),TemplateVersionId),NEWID(),DefinitionJson,N'DEV controlled Export only; not business sign-off.' FROM cfg.TemplateVersion WHERE SourceCode IN('XK_1000','XK_6000') AND VersionNo=990002;
 UPDATE r SET PolicySnapshotJson=t.NewPolicy FROM ingest.SubmissionRequirement r JOIN @target t ON t.RequirementId=r.RequirementId;
 IF @@ROWCOUNT<>48 THROW 51000,'XK_POLICY_UPDATE_COUNT_MISMATCH',1;
 INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,BeforeJson,AfterJson,Reason)
 SELECT 'SYSTEM','EXPORT_V7_DEV_POLICY_SEEDED','SubmissionRequirement',CONVERT(nvarchar(200),RequirementId),NEWID(),OldPolicy,NewPolicy,N'DEV V7 release-bound monthly Export.' FROM @target;
 IF EXISTS(SELECT 1 FROM @target t JOIN ingest.SubmissionRequirement r ON r.RequirementId=t.RequirementId WHERE ISNULL(r.ActiveBatchId,-1)<>ISNULL(t.ActiveBatchId,-1) OR r.PolicySnapshotJson<>t.NewPolicy) THROW 51000,'ACTIVE_POINTER_CHANGED',1;
 COMMIT;
END TRY
BEGIN CATCH IF XACT_STATE()<>0 ROLLBACK; THROW; END CATCH;
SELECT TemplateVersionId,SourceCode,VersionNo,Status,DefinitionJson FROM cfg.TemplateVersion WHERE SourceCode IN('XK_1000','XK_6000') AND VersionNo IN(990001,990002) ORDER BY SourceCode,VersionNo;
SELECT SourceCode,COUNT(*) AS V7Requirements FROM @target GROUP BY SourceCode;
PRINT 'M10304_05_EXPORT_SUBMISSION_SCHEMA_PASS';
