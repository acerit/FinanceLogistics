/* Local Portal TEST only. Run via sqlcmd -b -v Apply=0 or Apply=1.
   Apply=0 is read-only except temporary objects/locks. Stop API/Worker before Apply.
   The LocalTestCredential table is deliberately NOT a Server UAT or Production migration. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 10000;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
    THROW 51000,'Wrong database or instance.',1;
DECLARE @Apply int=$(Apply);
IF @Apply NOT IN(0,1) THROW 51000,'Apply must be 0 or 1.',1;
SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @lock int;
 EXEC @lock=sys.sp_getapplock @Resource=N'FinanceLogistics.UAT05A.Identity',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
 IF @lock<0 THROW 51000,'Identity maintenance lock unavailable.',1;
 IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'Pending jobs; reconcile before maintenance.',1;
 IF OBJECT_ID(N'sec.LocalTestCredential',N'U') IS NOT NULL THROW 51000,'LocalTestCredential already exists. Verify existing migration; do not rerun blindly.',1;
 IF COL_LENGTH(N'sec.AuthSession',N'AuthenticationMethod') IS NULL OR COL_LENGTH(N'sec.AuthSession',N'ExternalIdentityId') IS NULL
    OR OBJECT_ID(N'sec.ExternalIdentity',N'U') IS NULL
    OR OBJECT_ID(N'sec.CK_AuthSession_AuthenticationMethod',N'C') IS NULL
    THROW 51000,'Existing SAML/LDAP session schema required.',1;
 IF EXISTS(SELECT 1 FROM sec.AppUser WHERE WindowsSid LIKE N'LOCALTEST:%') OR EXISTS(SELECT 1 FROM sec.LoginAlias WHERE NormalizedAlias LIKE N'TEST.%')
    THROW 51000,'Reserved Local TEST identity namespace already occupied.',1;
 IF EXISTS(SELECT 1 FROM sec.AuthSession WHERE AuthenticationMethod NOT IN('LDAP','SAML')) THROW 51000,'Unexpected existing session method.',1;
 IF (SELECT COUNT(*) FROM cfg.SourceType WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000') AND OwnerRoleCode='LOGISTICS')<>2
    THROW 51000,'Legacy source catalog differs.',1;
 IF EXISTS(SELECT 1 FROM cfg.TemplateVersion WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000'))
    OR EXISTS(SELECT 1 FROM cfg.SubmissionRule WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000'))
    OR EXISTS(SELECT 1 FROM ingest.SubmissionRequirement WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000'))
    OR EXISTS(SELECT 1 FROM ingest.ImportBatch WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000'))
    THROW 51000,'Legacy source dependencies exist. No changes made.',1;
 DECLARE @expected table(SourceCode varchar(40) PRIMARY KEY,OwnerRoleCode varchar(30),ScopeCode varchar(40));
 INSERT @expected VALUES
 ('PO_UPDATED','FINANCE','FINANCE_SHARED'),('AP_REPORT','FINANCE','FINANCE_SHARED'),('RECEIPT_APPLICATION','FINANCE','FINANCE_SHARED'),
 ('SUPPLIER_PAYMENT_REGISTER','FINANCE','FINANCE_SHARED'),('EX_VND','FINANCE','FINANCE_SHARED'),('EX_USD','FINANCE','FINANCE_SHARED'),
 ('NK_1000','LOGISTICS','SITE_1000'),('XK_1000','LOGISTICS','SITE_1000'),('OTHER_IMPORT_1000','LOGISTICS','SITE_1000'),('OTHER_EXPORT_1000','LOGISTICS','SITE_1000'),('PIN_TEST_1000','LOGISTICS','SITE_1000'),
 ('NK_6000','LOGISTICS','SITE_6000'),('XK_6000','LOGISTICS','SITE_6000'),('OTHER_IMPORT_6000','LOGISTICS','SITE_6000'),('OTHER_EXPORT_6000','LOGISTICS','SITE_6000');
 IF EXISTS(SELECT SourceCode FROM @expected EXCEPT SELECT SourceCode FROM cfg.SourceType WHERE IsActive=1)
    OR EXISTS(SELECT SourceCode FROM cfg.SourceType WHERE IsActive=1 AND SourceCode NOT IN('LOGISTICS_1000','LOGISTICS_6000') EXCEPT SELECT SourceCode FROM @expected)
    OR EXISTS(SELECT SourceCode,OwnerRoleCode,ScopeCode FROM @expected EXCEPT SELECT s.SourceCode,s.OwnerRoleCode,ss.ScopeCode FROM cfg.SourceType s JOIN cfg.SourceScope ss ON ss.SourceCode=s.SourceCode WHERE s.IsActive=1)
    OR EXISTS(SELECT s.SourceCode,s.OwnerRoleCode,ss.ScopeCode FROM cfg.SourceType s JOIN cfg.SourceScope ss ON ss.SourceCode=s.SourceCode WHERE s.IsActive=1 AND s.SourceCode NOT IN('LOGISTICS_1000','LOGISTICS_6000') EXCEPT SELECT SourceCode,OwnerRoleCode,ScopeCode FROM @expected)
    THROW 51000,'Expected 15 active source/scope/owner rows differ.',1;
 DECLARE @expectedSites table(ScopeCode varchar(40),SiteCode nvarchar(20));
 INSERT @expectedSites VALUES('FINANCE_SHARED',N'1000'),('FINANCE_SHARED',N'6000'),('SITE_1000',N'1000'),('SITE_6000',N'6000');
 IF EXISTS(SELECT ScopeCode,SiteCode FROM @expectedSites EXCEPT SELECT s.ScopeCode,s.SiteCode FROM cfg.ScopeSite s JOIN cfg.Site t ON t.SiteCode=s.SiteCode WHERE t.IsActive=1)
    OR EXISTS(SELECT ScopeCode,SiteCode FROM cfg.ScopeSite WHERE ScopeCode IN('FINANCE_SHARED','SITE_1000','SITE_6000') EXCEPT SELECT ScopeCode,SiteCode FROM @expectedSites)
    THROW 51000,'Scope site assignment differs.',1;
 IF (SELECT COUNT(*) FROM cfg.Site WHERE IsActive=1)<>2 THROW 51000,'Expected exactly two active sites.',1;
 IF EXISTS(SELECT SourceCode,ScopeCode FROM @expected EXCEPT SELECT r.SourceCode,r.ScopeCode FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId WHERE p.PeriodCode='2026-09' AND r.IsRequired=1)
    OR (SELECT COUNT(*) FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId WHERE p.PeriodCode='2026-09')<>15
    THROW 51000,'September 2026 requirements differ.',1;
 SELECT RequirementId,ActiveBatchId INTO #BeforeRequirements FROM ingest.SubmissionRequirement;
 SELECT COUNT(*) AS ActiveSourcesBefore FROM cfg.SourceType WHERE IsActive=1;
 SELECT SourceCode,IsActive FROM cfg.SourceType WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000');
 IF @Apply=0
 BEGIN
    ROLLBACK;
    SELECT 'UAT05A_CATALOG_IDENTITY_PREFLIGHT_PASS' AS Result;
    RETURN;
 END;
 UPDATE cfg.SourceType SET IsActive=0 WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000') AND IsActive=1;
 CREATE TABLE sec.LocalTestCredential(
    UserId bigint NOT NULL CONSTRAINT PK_LocalTestCredential PRIMARY KEY,
    Salt binary(32) NOT NULL,
    PasswordHash binary(32) NOT NULL,
    ChangedAtUtc datetime2(3) NOT NULL,
    ExpiresAtUtc datetime2(3) NOT NULL,
    FailedAttempts int NOT NULL CONSTRAINT DF_LocalTestCredential_Failures DEFAULT(0),
    LockoutUntilUtc datetime2(3) NULL,
    CONSTRAINT FK_LocalTestCredential_User FOREIGN KEY(UserId) REFERENCES sec.AppUser(UserId),
    CONSTRAINT CK_LocalTestCredential_Expiry CHECK(ExpiresAtUtc>ChangedAtUtc),
    CONSTRAINT CK_LocalTestCredential_Lock CHECK((FailedAttempts BETWEEN 0 AND 4 AND LockoutUntilUtc IS NULL) OR (FailedAttempts=5 AND LockoutUntilUtc IS NOT NULL))
 );
 ALTER TABLE sec.AuthSession DROP CONSTRAINT CK_AuthSession_AuthenticationMethod;
 ALTER TABLE sec.AuthSession WITH CHECK ADD CONSTRAINT CK_AuthSession_AuthenticationMethod CHECK(
    (AuthenticationMethod IN('LDAP','LOCAL') AND ExternalIdentityId IS NULL) OR
    (AuthenticationMethod='SAML' AND ExternalIdentityId IS NOT NULL));
 IF (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1)<>15 THROW 51000,'Post-migration source count differs.',1;
 IF EXISTS(SELECT RequirementId,ActiveBatchId FROM #BeforeRequirements EXCEPT SELECT RequirementId,ActiveBatchId FROM ingest.SubmissionRequirement)
    OR EXISTS(SELECT RequirementId,ActiveBatchId FROM ingest.SubmissionRequirement EXCEPT SELECT RequirementId,ActiveBatchId FROM #BeforeRequirements)
    THROW 51000,'Requirement pointers changed.',1;
 COMMIT;
 SELECT 'UAT05A_CATALOG_IDENTITY_MIGRATION_PASS' AS Result;
 SELECT OwnerRoleCode,COUNT(*) AS ActiveSourceCount FROM cfg.SourceType WHERE IsActive=1 GROUP BY OwnerRoleCode;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK;
 THROW;
END CATCH;
