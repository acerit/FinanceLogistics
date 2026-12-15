/* Parameterized batch called only by UAT05A_ManageAccount.ps1. No password text. Local Portal TEST only. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 10000;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
 THROW 51000,'Wrong database or instance.',1;
IF OBJECT_ID(N'sec.LocalTestCredential',N'U') IS NULL THROW 51000,'Apply UAT05A migration first.',1;
IF @Action NOT IN('ProvisionLocal','ResetLocal','DisableLocal','RevokeLocal','ProvisionAD','ChangeADAccess','DisableAD','EnableAD','RevokeAD')
 THROW 51000,'Unknown account action.',1;
DECLARE @local bit=CASE WHEN @Action IN('ProvisionLocal','ResetLocal','DisableLocal','RevokeLocal') THEN 1 ELSE 0 END;
DECLARE @create bit=CASE WHEN @Action IN('ProvisionLocal','ProvisionAD') THEN 1 ELSE 0 END;
DECLARE @now datetime2(3)=SYSUTCDATETIME(), @actor bigint, @id bigint, @lock int;
SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
BEGIN TRY
 BEGIN TRANSACTION;
 EXEC @lock=sys.sp_getapplock @Resource=N'FinanceLogistics.UAT05A.Identity',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
 IF @lock<0 THROW 51000,'Identity maintenance lock unavailable.',1;
 IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING')) THROW 51000,'Pending jobs; reconcile before maintenance.',1;
 SELECT @actor=u.UserId FROM sec.AppUser u JOIN sec.UserRole r ON r.UserId=u.UserId AND r.RoleCode='SYSTEM_ADMIN' JOIN sec.DirectoryAccount d ON d.UserId=u.UserId AND d.DirectoryKey='CORPORATE' WHERE u.WindowsSid=@ActorSid AND u.IsActive=1 AND u.WindowsSid LIKE N'S-1-5-21-%';
 IF @actor IS NULL THROW 51000,'Run as the currently provisioned active corporate SYSTEM_ADMIN Windows identity.',1;
 IF @local=1
 BEGIN
    IF @TargetSid NOT IN(N'LOCALTEST:TEST.ITADMIN',N'LOCALTEST:TEST.FINANCE',N'LOCALTEST:TEST.LOGISTICS1000',N'LOCALTEST:TEST.LOGISTICS6000')
       OR @Sam<>SUBSTRING(@TargetSid,11,184) OR @Upn IS NOT NULL THROW 51000,'Invalid reserved local identity.',1;
    IF @Action IN('ProvisionLocal','ResetLocal') AND (@Salt IS NULL OR @Hash IS NULL OR DATALENGTH(@Salt)<>32 OR DATALENGTH(@Hash)<>32 OR @Days NOT BETWEEN 1 AND 7)
       THROW 51000,'Local credential inputs invalid.',1;
    IF @Action='ProvisionLocal' AND NOT (
       (@Sam=N'TEST.ITADMIN' AND @Role='SYSTEM_ADMIN' AND @Site IS NULL) OR
       (@Sam=N'TEST.FINANCE' AND @Role='FINANCE' AND @Site IS NULL) OR
       (@Sam=N'TEST.LOGISTICS1000' AND @Role='LOGISTICS' AND @Site=N'1000') OR
       (@Sam=N'TEST.LOGISTICS6000' AND @Role='LOGISTICS' AND @Site=N'6000'))
       THROW 51000,'Reserved alias must match its fixed test role and site.',1;
 END
 ELSE IF @TargetSid NOT LIKE N'S-1-5-21-%' OR @Sam IS NULL OR @Upn IS NULL OR UPPER(@Sam) LIKE N'TEST.%' OR UPPER(@Upn) LIKE N'TEST.%'
    THROW 51000,'Trusted corporate directory identity required.',1;
 IF @Action IN('ProvisionAD','ProvisionLocal','ChangeADAccess') AND
    (@Role IS NULL OR @Role NOT IN('FINANCE','LOGISTICS','SYSTEM_ADMIN') OR
     (@Role='LOGISTICS' AND (@Site IS NULL OR NOT EXISTS(SELECT 1 FROM cfg.Site WHERE SiteCode=@Site AND IsActive=1 AND SiteCode IN(N'1000',N'6000')))) OR
     (@Role<>'LOGISTICS' AND @Site IS NOT NULL)) THROW 51000,'Invalid role/site assignment.',1;
 SELECT @id=UserId FROM sec.AppUser WITH(UPDLOCK,HOLDLOCK) WHERE WindowsSid=@TargetSid;
 IF @id=@actor THROW 51000,'Cannot change your own administrator account in this tool.',1;
 IF @create=1
 BEGIN
    IF @id IS NOT NULL THROW 51000,'Identity exists. Use the appropriate reviewed change/reset action.',1;
    IF @DisplayName IS NULL OR LEN(@DisplayName)=0 THROW 51000,'Display name required.',1;
    IF EXISTS(SELECT 1 FROM sec.LoginAlias WHERE NormalizedAlias=UPPER(@Sam) OR (@Upn IS NOT NULL AND NormalizedAlias=UPPER(@Upn)))
       THROW 51000,'Alias collision; no account created.',1;
    INSERT sec.AppUser(WindowsSid,Upn,DisplayName) VALUES(@TargetSid,@Upn,@DisplayName);
    SET @id=CONVERT(bigint,SCOPE_IDENTITY());
    IF @local=1
      INSERT sec.LocalTestCredential(UserId,Salt,PasswordHash,ChangedAtUtc,ExpiresAtUtc) VALUES(@id,@Salt,@Hash,@now,DATEADD(day,@Days,@now));
    ELSE
      INSERT sec.DirectoryAccount(UserId,DirectoryKey,SamAccountName) VALUES(@id,'CORPORATE',@Sam);
    INSERT sec.LoginAlias(NormalizedAlias,UserId)
       SELECT DISTINCT UPPER(a),@id FROM (VALUES(@Sam),(@Upn)) v(a) WHERE a IS NOT NULL;
    INSERT sec.UserRole(UserId,RoleCode,GrantedByUserId) VALUES(@id,@Role,@actor);
    IF @Role='LOGISTICS' INSERT sec.UserSite(UserId,SiteCode) VALUES(@id,@Site);
 END
 ELSE
 BEGIN
    IF @id IS NULL THROW 51000,'Account not provisioned.',1;
    IF @local=1 AND (NOT EXISTS(SELECT 1 FROM sec.LocalTestCredential WHERE UserId=@id) OR EXISTS(SELECT 1 FROM sec.DirectoryAccount WHERE UserId=@id) OR EXISTS(SELECT 1 FROM sec.ExternalIdentity WHERE UserId=@id))
       THROW 51000,'Not an independent local test account.',1;
    IF @local=0 AND (NOT EXISTS(SELECT 1 FROM sec.DirectoryAccount WHERE UserId=@id AND DirectoryKey='CORPORATE' AND SamAccountName=@Sam) OR EXISTS(SELECT 1 FROM sec.LocalTestCredential WHERE UserId=@id))
       THROW 51000,'Not the expected corporate account. Review directory changes separately.',1;
    IF @Action='ChangeADAccess'
    BEGIN
       DELETE FROM sec.UserSite WHERE UserId=@id;
       DELETE FROM sec.UserRole WHERE UserId=@id;
       INSERT sec.UserRole(UserId,RoleCode,GrantedByUserId) VALUES(@id,@Role,@actor);
       IF @Role='LOGISTICS' INSERT sec.UserSite(UserId,SiteCode) VALUES(@id,@Site);
    END;
    IF @Action='ResetLocal'
    BEGIN
       UPDATE sec.LocalTestCredential SET Salt=@Salt,PasswordHash=@Hash,ChangedAtUtc=@now,ExpiresAtUtc=DATEADD(day,@Days,@now),FailedAttempts=0,LockoutUntilUtc=NULL WHERE UserId=@id;
       UPDATE sec.AppUser SET IsActive=1 WHERE UserId=@id;
    END;
    IF @Action IN('DisableLocal','DisableAD') UPDATE sec.AppUser SET IsActive=0 WHERE UserId=@id;
    IF @Action='EnableAD' UPDATE sec.AppUser SET IsActive=1 WHERE UserId=@id;
    UPDATE sec.AuthSession SET RevokedAtUtc=@now WHERE UserId=@id AND RevokedAtUtc IS NULL;
 END;
 -- Keep the corporate admin grantor available throughout this operation.
 IF NOT EXISTS(SELECT 1 FROM sec.AppUser u JOIN sec.UserRole r ON r.UserId=u.UserId AND r.RoleCode='SYSTEM_ADMIN' JOIN sec.DirectoryAccount d ON d.UserId=u.UserId WHERE u.UserId=@actor AND u.IsActive=1)
    THROW 51000,'Corporate administrator must remain active.',1;
 INSERT sec.IdentityAudit(UserId,ActorUserId,EventCode,OccurredAtUtc,CorrelationId)
 VALUES(@id,@actor,CASE @Action WHEN 'ProvisionLocal' THEN 'LOCAL_TEST_PROVISIONED' WHEN 'ResetLocal' THEN 'LOCAL_TEST_PASSWORD_RESET' WHEN 'DisableLocal' THEN 'LOCAL_TEST_DISABLED' WHEN 'RevokeLocal' THEN 'LOCAL_TEST_SESSIONS_REVOKED' WHEN 'ProvisionAD' THEN 'USER_PROVISIONED' WHEN 'ChangeADAccess' THEN 'USER_ACCESS_CHANGED' WHEN 'DisableAD' THEN 'USER_DISABLED' WHEN 'EnableAD' THEN 'USER_ENABLED' ELSE 'USER_SESSIONS_REVOKED' END,@now,CONVERT(nvarchar(36),NEWID()));
 COMMIT;
 SELECT 'UAT05A_ACCOUNT_ACTION_PASS' AS Result,@Action AS AccountAction,@id AS UserId;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK;
 THROW;
END CATCH;
