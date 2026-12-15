SET NOCOUNT ON;
IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
 THROW 51000,'Wrong database or instance.',1;
IF OBJECT_ID(N'sec.LocalTestCredential',N'U') IS NULL THROW 51000,'Local test migration missing.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'sec.AuthSession') AND name='CK_AuthSession_AuthenticationMethod' AND is_disabled=0 AND is_not_trusted=0 AND definition LIKE '%LOCAL%')
 THROW 51000,'Session constraint not verified.',1;
IF (SELECT COUNT(*) FROM cfg.SourceType WHERE IsActive=1)<>15 OR EXISTS(SELECT 1 FROM cfg.SourceType WHERE SourceCode IN('LOGISTICS_1000','LOGISTICS_6000') AND IsActive=1)
 THROW 51000,'Catalog not normalized.',1;
IF EXISTS(SELECT 1 FROM sec.LocalTestCredential l JOIN sec.AppUser u ON u.UserId=l.UserId WHERE u.WindowsSid NOT IN(N'LOCALTEST:TEST.ITADMIN',N'LOCALTEST:TEST.FINANCE',N'LOCALTEST:TEST.LOGISTICS1000',N'LOCALTEST:TEST.LOGISTICS6000') OR u.Upn IS NOT NULL OR EXISTS(SELECT 1 FROM sec.DirectoryAccount d WHERE d.UserId=u.UserId) OR EXISTS(SELECT 1 FROM sec.ExternalIdentity e WHERE e.UserId=u.UserId))
 THROW 51000,'Invalid local test identity binding.',1;
SELECT OwnerRoleCode,COUNT(*) AS ActiveSourceCount FROM cfg.SourceType WHERE IsActive=1 GROUP BY OwnerRoleCode;
SELECT u.UserId,u.DisplayName,u.IsActive,CASE WHEN l.UserId IS NULL THEN 'DIRECTORY_OR_EXTERNAL' ELSE 'LOCAL_TEST' END AS IdentityKind,r.RoleCode,s.SiteCode,
 CASE WHEN l.UserId IS NULL THEN NULL WHEN l.ExpiresAtUtc<=SYSUTCDATETIME() THEN 'EXPIRED' WHEN l.LockoutUntilUtc>SYSUTCDATETIME() THEN 'LOCKED' ELSE 'AVAILABLE' END AS LocalStatus
 FROM sec.AppUser u LEFT JOIN sec.LocalTestCredential l ON l.UserId=u.UserId LEFT JOIN sec.UserRole r ON r.UserId=u.UserId LEFT JOIN sec.UserSite s ON s.UserId=u.UserId ORDER BY u.UserId,r.RoleCode,s.SiteCode;
SELECT AuthenticationMethod, COUNT(*) AS UnrevokedUnexpiredSessions FROM sec.AuthSession WHERE RevokedAtUtc IS NULL AND ExpiresAtUtc>SYSUTCDATETIME() GROUP BY AuthenticationMethod;
SELECT 'UAT05A_DB_VERIFY_PASS' AS Result;
