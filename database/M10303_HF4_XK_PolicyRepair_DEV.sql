/* DEV ONLY. Run with API/Worker stopped. Preview first (@Apply=0).
   Repairs only the exact legacy XK policy from T4_002_seed_dev.sql for 2026-10.
   No requirement creation, no changes to batches, releases, templates or active pointers.
   Run M10304_05_ExportSubmission_DEV.sql afterwards, not in the same execution. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @Apply bit=0;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test'
 OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1 OR @@TRANCOUNT<>0
 THROW 51000,'EXPECTED_DEV_PORTAL_LOCALDB',1;
DECLARE @Legacy nvarchar(max)=N'{"purpose":"DEV_TRADE_LAYOUT_VALIDATION","ingestionMode":"SNAPSHOT","logisticsPeriodMode":"EXPLICIT_RANGE","coverageProperty":"IssuedDate","coverageStart":"2026-01-01","coverageEndExclusive":"2027-01-01","dateTextCentury":2000,"maxBytes":10485760,"maxRows":10000,"businessPolicySignedOff":false,"remindersEnabled":false}';
DECLARE @matrix table(PeriodCode char(7),SourceCode varchar(40),ExpectedScope varchar(40),PeriodId int NULL,PeriodStatus varchar(40) NULL,StartDate date NULL,EndDateExclusive date NULL,RequirementId bigint NULL,SubmissionRuleId bigint NULL,ActiveBatchId bigint NULL,OldPolicy nvarchar(max) NULL,Compatibility varchar(60) NULL,Repairable bit NOT NULL DEFAULT 0,NewPolicy nvarchar(max) NULL,PRIMARY KEY(PeriodCode,SourceCode));
DECLARE @repairCount int;
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID(N'ingest.PoExportSiteRelease',N'U') IS NULL THROW 51000,'EXPORT_HANDOFF_REQUIRED',1;
 IF EXISTS(SELECT 1 FROM cfg.TemplateVersion WHERE SourceCode IN('XK_1000','XK_6000') AND VersionNo=990002) THROW 51000,'V7_ALREADY_EXISTS_DO_NOT_RESEED',1;
 IF (SELECT COUNT(*) FROM cfg.TemplateVersion t JOIN sec.AppUser u ON u.UserId=t.ApprovedByUserId AND u.IsActive=1
 WHERE t.SourceCode IN('XK_1000','XK_6000') AND t.Status='APPROVED' AND t.VersionNo=990001 AND JSON_VALUE(t.DefinitionJson,'$.profile')=t.SourceCode+'_HEADER1_V6_MONTHLY')<>2
 THROW 51000,'EXPECTED_V6_TEMPLATES',1;
 ;WITH months AS (SELECT CONVERT(date,'20260101',112) AS d UNION ALL SELECT DATEADD(month,1,d) FROM months WHERE d<CONVERT(date,'20271201',112))
 INSERT @matrix(PeriodCode,SourceCode,ExpectedScope,PeriodId,PeriodStatus,StartDate,EndDateExclusive,RequirementId,SubmissionRuleId,ActiveBatchId,OldPolicy)
 SELECT CONVERT(char(7),m.d,126),s.SourceCode,s.ScopeCode,p.PeriodId,p.Status,p.StartDate,p.EndDateExclusive,r.RequirementId,r.SubmissionRuleId,r.ActiveBatchId,r.PolicySnapshotJson
 FROM months m CROSS JOIN (VALUES('XK_1000','SITE_1000'),('XK_6000','SITE_6000')) s(SourceCode,ScopeCode)
 LEFT JOIN cfg.ReportingPeriod p WITH(UPDLOCK,HOLDLOCK) ON p.PeriodCode=CONVERT(char(7),m.d,126)
 LEFT JOIN ingest.SubmissionRequirement r WITH(UPDLOCK,HOLDLOCK) ON r.PeriodId=p.PeriodId AND r.SourceCode=s.SourceCode AND r.ScopeCode=s.ScopeCode
 OPTION(MAXRECURSION 24);
 UPDATE @matrix SET Compatibility=CASE
 WHEN PeriodId IS NULL THEN 'MISSING_PERIOD'
 WHEN PeriodStatus<>'OPEN' THEN 'PERIOD_NOT_OPEN'
 WHEN StartDate<>CONVERT(date,PeriodCode+'-01',23) OR EndDateExclusive<>DATEADD(month,1,StartDate) THEN 'PERIOD_RANGE_INVALID'
 WHEN RequirementId IS NULL THEN 'MISSING_EXPECTED_REQUIREMENT'
 WHEN SubmissionRuleId IS NOT NULL THEN 'SUBMISSION_RULE_PRESENT'
 WHEN ISJSON(OldPolicy)<>1 THEN 'INVALID_POLICY_JSON'
 WHEN ISNULL(JSON_VALUE(OldPolicy,'$.purpose'),'')<>'PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF' THEN 'PURPOSE_MISMATCH'
 WHEN ISNULL(JSON_VALUE(OldPolicy,'$.businessPolicySignedOff'),'')<>'false' THEN 'SIGNOFF_MISMATCH'
 WHEN ISNULL(JSON_VALUE(OldPolicy,'$.ingestionMode'),'')<>'SNAPSHOT' THEN 'INGESTION_MODE_MISMATCH'
 WHEN ISNULL(JSON_VALUE(OldPolicy,'$.requiredProfile'),'')<>SourceCode+'_HEADER1_V6_MONTHLY' THEN 'PROFILE_MISMATCH'
 WHEN ISNULL(JSON_VALUE(OldPolicy,'$.logisticsPeriodMode'),'')<>'SELECTED_MONTH' THEN 'PERIOD_MODE_MISMATCH'
 WHEN ISNULL(JSON_VALUE(OldPolicy,'$.coverageProperty'),'')<>'CreatedDate' THEN 'COVERAGE_PROPERTY_MISMATCH'
 WHEN ISNULL(JSON_VALUE(OldPolicy,'$.dateTextCentury'),'')<>'2000' THEN 'DATE_TEXT_CENTURY_MISMATCH'
 ELSE 'V6_OK' END;
 -- Match the exact original seed semantically (including JSON types), not formatting/order.
 -- Restrict repair to the month explicitly seeded in T4_002, and preserve unknown policies.
 UPDATE m SET Repairable=1,NewPolicy=CONCAT(N'{"purpose":"PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF","ingestionMode":"SNAPSHOT","requiredProfile":"',m.SourceCode,N'_HEADER1_V6_MONTHLY","maxBytes":10485760,"maxRows":10000,"businessPolicySignedOff":false,"remindersEnabled":false,"requireExplicitWarningsAcceptance":true,"logisticsPeriodMode":"SELECTED_MONTH","coverageProperty":"CreatedDate","dateTextCentury":2000}')
 FROM @matrix m
 WHERE m.PeriodCode='2026-10' AND m.Compatibility='PURPOSE_MISMATCH'
 AND m.PeriodStatus='OPEN' AND m.StartDate=CONVERT(date,'20261001',112) AND m.EndDateExclusive=CONVERT(date,'20261101',112)
 AND m.RequirementId IS NOT NULL AND m.SubmissionRuleId IS NULL
 AND (SELECT COUNT(*) FROM OPENJSON(CASE WHEN ISJSON(m.OldPolicy)=1 THEN m.OldPolicy ELSE N'{}' END))=(SELECT COUNT(*) FROM OPENJSON(@Legacy))
 AND NOT EXISTS(SELECT [key],[value],[type] FROM OPENJSON(CASE WHEN ISJSON(m.OldPolicy)=1 THEN m.OldPolicy ELSE N'{}' END) EXCEPT SELECT [key],[value],[type] FROM OPENJSON(@Legacy))
 AND NOT EXISTS(SELECT [key],[value],[type] FROM OPENJSON(@Legacy) EXCEPT SELECT [key],[value],[type] FROM OPENJSON(CASE WHEN ISJSON(m.OldPolicy)=1 THEN m.OldPolicy ELSE N'{}' END));
 SELECT SourceCode,COUNT(*) AS ExpectedRequirements,COUNT(RequirementId) AS ExistingRequirements,
 SUM(CASE WHEN Compatibility='V6_OK' THEN 1 ELSE 0 END) AS CompatibleV6,
 SUM(CONVERT(int,Repairable)) AS KnownLegacyRepairable,
 SUM(CASE WHEN Compatibility<>'V6_OK' AND Repairable=0 THEN 1 ELSE 0 END) AS NeedsManualReview
 FROM @matrix GROUP BY SourceCode ORDER BY SourceCode;
 SELECT PeriodCode,SourceCode,ExpectedScope,PeriodStatus,StartDate,EndDateExclusive,RequirementId,SubmissionRuleId,ActiveBatchId,Compatibility,Repairable,OldPolicy,NewPolicy
 FROM @matrix WHERE Compatibility<>'V6_OK' ORDER BY PeriodCode,SourceCode;
 -- Extra/mis-scoped XK requirements in the target window, if any.
 SELECT p.PeriodCode,r.SourceCode,r.ScopeCode,r.RequirementId,r.PolicySnapshotJson
 FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
 WHERE r.SourceCode IN('XK_1000','XK_6000') AND p.PeriodCode BETWEEN '2026-01' AND '2027-12' AND r.ScopeCode<>'SITE_'+RIGHT(r.SourceCode,4)
 ORDER BY p.PeriodCode,r.SourceCode;
 IF EXISTS(SELECT 1 FROM @matrix WHERE Compatibility<>'V6_OK' AND Repairable=0)
 BEGIN
  IF @Apply=1 THROW 51000,'UNRECOGNIZED_XK_CONFIGURATION_NO_CHANGES',1;
  ROLLBACK; PRINT 'M10303_HF4_REVIEW_REQUIRED'; RETURN;
 END;
 SELECT @repairCount=COUNT(*) FROM @matrix WHERE Repairable=1;
 IF @repairCount=0 BEGIN ROLLBACK; PRINT 'M10303_HF4_ALL_48_V6_ALREADY_COMPATIBLE'; RETURN; END;
 IF @Apply=0 BEGIN ROLLBACK; PRINT 'M10303_HF4_XK_PREVIEW_READY'; RETURN; END;
 IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'QUEUE_NOT_IDLE',1;
 UPDATE r SET PolicySnapshotJson=m.NewPolicy FROM ingest.SubmissionRequirement r JOIN @matrix m ON m.RequirementId=r.RequirementId WHERE m.Repairable=1 AND r.PolicySnapshotJson=m.OldPolicy;
 IF @@ROWCOUNT<>@repairCount THROW 51000,'XK_REPAIR_COUNT_MISMATCH',1;
 INSERT ops.AuditEvent(ActorKind,ActionCode,EntityType,EntityId,CorrelationId,BeforeJson,AfterJson,Reason)
 SELECT 'SYSTEM','XK_DEV_LEGACY_POLICY_REPAIRED','SubmissionRequirement',CONVERT(nvarchar(200),RequirementId),NEWID(),OldPolicy,NewPolicy,N'DEV legacy XK seed compatibility; selected-month CreatedDate; preserve historical batches and active pointers.' FROM @matrix WHERE Repairable=1;
 IF EXISTS(SELECT 1 FROM @matrix m JOIN ingest.SubmissionRequirement r ON r.RequirementId=m.RequirementId WHERE ISNULL(r.ActiveBatchId,-1)<>ISNULL(m.ActiveBatchId,-1) OR r.PolicySnapshotJson<>CASE WHEN m.Repairable=1 THEN m.NewPolicy ELSE m.OldPolicy END)
 THROW 51000,'XK_POSTCONDITION_FAILED',1;
 IF (SELECT COUNT(*) FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
 WHERE r.SourceCode IN('XK_1000','XK_6000') AND r.ScopeCode='SITE_'+RIGHT(r.SourceCode,4)
 AND p.PeriodCode BETWEEN '2026-01' AND '2027-12' AND p.Status='OPEN' AND p.PeriodCode=CONVERT(char(7),p.StartDate,126) AND DAY(p.StartDate)=1 AND p.EndDateExclusive=DATEADD(month,1,p.StartDate)
 AND r.SubmissionRuleId IS NULL AND JSON_VALUE(r.PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF'
 AND JSON_VALUE(r.PolicySnapshotJson,'$.businessPolicySignedOff')='false' AND JSON_VALUE(r.PolicySnapshotJson,'$.ingestionMode')='SNAPSHOT'
 AND JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile')=r.SourceCode+'_HEADER1_V6_MONTHLY'
 AND JSON_VALUE(r.PolicySnapshotJson,'$.logisticsPeriodMode')='SELECTED_MONTH' AND JSON_VALUE(r.PolicySnapshotJson,'$.coverageProperty')='CreatedDate' AND JSON_VALUE(r.PolicySnapshotJson,'$.dateTextCentury')='2000')<>48
 THROW 51000,'EXPECTED_48_COMPATIBLE_XK_REQUIREMENTS_AFTER_REPAIR',1;
 COMMIT;
 SELECT m.PeriodCode,r.SourceCode,r.RequirementId,r.ActiveBatchId,JSON_VALUE(r.PolicySnapshotJson,'$.requiredProfile') AS RequiredProfile,JSON_VALUE(r.PolicySnapshotJson,'$.coverageProperty') AS CoverageProperty FROM @matrix m JOIN ingest.SubmissionRequirement r ON r.RequirementId=m.RequirementId WHERE m.Repairable=1 ORDER BY m.SourceCode;
 PRINT 'M10303_HF4_XK_POLICY_PASS_48';
END TRY
BEGIN CATCH IF XACT_STATE()<>0 ROLLBACK; THROW; END CATCH;
