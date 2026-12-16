-- DBA-approved application-only grants. Default preview. No SQL login/password or shared server changes.
SET NOCOUNT ON; SET XACT_ABORT ON; SET LOCK_TIMEOUT 10000;
DECLARE @Apply bit=0;
DECLARE @ApprovalReference nvarchar(200)=N'';
IF DB_NAME()<>N'FinanceLogistics_UAT' OR ISNULL(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),N'')<>N'VNSGNWAPP1\SQLSERVER' OR @@TRANCOUNT<>0
 OR NOT EXISTS(SELECT 1 FROM cfg.UatDeployment WHERE DeploymentId=1 AND ReleaseMarker=N'FINLOG_SERVER_UAT_RC01' AND SqlServerName=N'VNSGNWAPP1\SQLSERVER')
 THROW 51000,'WRONG_UAT_TARGET',1;
IF OBJECT_ID(N'src.PoExportLine',N'U') IS NULL OR OBJECT_ID(N'ingest.PoExportSiteRelease',N'U') IS NULL
 THROW 51000,'APPLY_M10305_SCHEMA_FIRST',1;
IF NOT EXISTS(SELECT 1 FROM sys.database_role_members WHERE role_principal_id=DATABASE_PRINCIPAL_ID(N'fl_uat_api') AND member_principal_id=DATABASE_PRINCIPAL_ID(N'finlog_uat_api'))
 OR NOT EXISTS(SELECT 1 FROM sys.database_role_members WHERE role_principal_id=DATABASE_PRINCIPAL_ID(N'fl_uat_worker') AND member_principal_id=DATABASE_PRINCIPAL_ID(N'finlog_uat_worker'))
 OR EXISTS(SELECT 1 FROM sys.database_role_members WHERE (role_principal_id=DATABASE_PRINCIPAL_ID(N'fl_uat_api') AND member_principal_id<>DATABASE_PRINCIPAL_ID(N'finlog_uat_api')) OR (role_principal_id=DATABASE_PRINCIPAL_ID(N'fl_uat_worker') AND member_principal_id<>DATABASE_PRINCIPAL_ID(N'finlog_uat_worker')))
 THROW 51000,'ROLE_MEMBERSHIP_MISMATCH',1;
IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'QUEUE_NOT_IDLE',1;
SELECT p.name,dp.state_desc,dp.permission_name,OBJECT_SCHEMA_NAME(dp.major_id) AS ObjectSchema,OBJECT_NAME(dp.major_id) AS ObjectName,dp.minor_id
FROM sys.database_permissions dp JOIN sys.database_principals p ON p.principal_id=dp.grantee_principal_id WHERE p.name IN(N'fl_uat_api',N'fl_uat_worker');
IF @Apply=0 BEGIN PRINT 'M10305_UAT_BUSINESS_GRANTS_PREVIEW'; RETURN; END;
IF NULLIF(LTRIM(RTRIM(@ApprovalReference)),N'') IS NULL OR LTRIM(@ApprovalReference) LIKE N'<%' THROW 51000,'DBA_APPROVAL_REQUIRED',1;
BEGIN TRY
 BEGIN TRANSACTION;
 GRANT INSERT ON OBJECT::ingest.StoredFile TO [fl_uat_api];
  GRANT INSERT,UPDATE ON OBJECT::ingest.ImportBatch TO [fl_uat_api];
  GRANT UPDATE ON OBJECT::ingest.SubmissionRequirement (ActiveBatchId) TO [fl_uat_api];
  GRANT UPDATE ON OBJECT::cfg.ReportingPeriod (DataRevision) TO [fl_uat_api];
  GRANT INSERT ON OBJECT::ingest.PoReleaseReview TO [fl_uat_api];
  GRANT INSERT ON OBJECT::ingest.PoSiteRelease TO [fl_uat_api];
  GRANT INSERT ON OBJECT::ingest.LogisticsHandoffBinding TO [fl_uat_api];
  GRANT INSERT,UPDATE ON OBJECT::ops.ProcessingJob TO [fl_uat_api];
  GRANT INSERT ON OBJECT::ops.AuditEvent TO [fl_uat_api],[fl_uat_worker];
  GRANT UPDATE ON OBJECT::ops.ProcessingJob TO [fl_uat_worker];
  GRANT UPDATE ON OBJECT::ingest.ImportBatch TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::ingest.ImportIssue TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::ingest.RawRow TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.ApReportLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.ExchangeUsdLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.ExchangeVndLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.ExportLogisticsLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.LogisticsNkLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.OtherTradeLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.PinTestLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.PoUpdateLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.ReceiptApplicationLine TO [fl_uat_worker];
  GRANT INSERT,DELETE ON OBJECT::src.SupplierPaymentLine TO [fl_uat_worker];
  GRANT INSERT ON OBJECT::ingest.PoExportSiteRelease TO [fl_uat_api];
  GRANT INSERT,DELETE ON OBJECT::src.PoExportLine TO [fl_uat_worker];
  COMMIT TRANSACTION;
  SELECT @ApprovalReference AS ApprovalReference;
  PRINT 'M10305_UAT_BUSINESS_GRANTS_PASS';
END TRY
BEGIN CATCH IF XACT_STATE()<>0 ROLLBACK TRANSACTION; THROW; END CATCH;
