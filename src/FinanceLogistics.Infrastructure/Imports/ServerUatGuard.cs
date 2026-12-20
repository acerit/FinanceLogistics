using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FinanceLogistics.Infrastructure.Imports;

// Explicit opt-in for this release only. A marker is a deployment safety control,
// not a replacement for SQL permissions or API authorization.
public sealed class ServerUatGuard
{
    public const string DatabaseName = "FinanceLogistics_UAT";
    public const string ReleaseMarker = "FINLOG_SERVER_UAT_RC01";
    public const string PolicyPurpose = "SERVER_UAT_ONLY_NOT_BUSINESS_SIGNOFF";
    public const string StorageRoot = @"E:\FinanceLogisticsData\UAT\FileStorage";
    public const string KeyRoot = @"E:\FinanceLogisticsData\UAT\Keys";
    public const string ConfigurationRoot = @"E:\FinanceLogisticsData\UAT\Configuration";
    public const string TargetServerName = @"VNSGNWAPP1\SQLSERVER";
    public const string LocalSqlDataSource = @"lpc:VNSGNWAPP1\SQLSERVER";
    // Legacy NPOI 2.7.5: require a bounded exception or an explicitly selected standing policy.
    // The original Kerberos diagnostic remains read-only. Local SQL is a separate opt-in.
    public static DateTimeOffset? ValidateLegacyRisk(bool writes, string? approval, string? expires, DateTimeOffset now, bool standing = false)
    {
        if (!writes || standing) return null;
        if (string.IsNullOrWhiteSpace(approval) || approval.TrimStart().StartsWith("<") ||
            !DateTimeOffset.TryParseExact(expires, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var until) || until <= now || until > now.AddDays(7))
            throw new InvalidOperationException("SERVER_UAT_LEGACY_RISK_APPROVAL_REQUIRED");
        return until;
    }
    private readonly string serverName;
    private readonly string expectedLogin;
    private readonly DateTimeOffset? tlsExceptionUntil;
    private readonly DateTimeOffset? dependencyExceptionUntil;
    private readonly DateTimeOffset? localSqlTlsUntil;
    private readonly bool standingLocalSql;
    public bool LocalSqlTls => standingLocalSql || localSqlTlsUntil.HasValue;
    private readonly DateTimeOffset? internalHttpBusinessUntil;
    private readonly bool standingHttpBusiness;
    public bool InternalHttp { get; }
    public bool InternalHttpBusiness => InternalHttp && (standingHttpBusiness || internalHttpBusinessUntil.HasValue) && IsCurrent;
    public int HttpPort { get; }
    public int HttpsPort { get; }
    public bool DiagnosticTls => tlsExceptionUntil.HasValue;
    public bool IsCurrent => (!tlsExceptionUntil.HasValue || tlsExceptionUntil.Value > DateTimeOffset.UtcNow) &&
        (!dependencyExceptionUntil.HasValue || dependencyExceptionUntil.Value > DateTimeOffset.UtcNow) &&
        (!localSqlTlsUntil.HasValue || localSqlTlsUntil.Value > DateTimeOffset.UtcNow) &&
        (!internalHttpBusinessUntil.HasValue || internalHttpBusinessUntil.Value > DateTimeOffset.UtcNow);
    public static string ConfigurationFile(string role)
    {
        if (role is not ("API" or "Worker")) throw new InvalidOperationException("SERVER_UAT_CONFIG_ROLE_INVALID");
        var directory = Path.Combine(ConfigurationRoot, role);
        RequireDirectory(directory, directory);
        var file = new FileInfo(Path.Combine(directory, "appsettings.UAT.private.json"));
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("SERVER_UAT_PRIVATE_CONFIG_REQUIRED");
        return file.FullName;
    }
    public static bool Flag(Func<string, string?> config, string key) => bool.TryParse(config(key), out var value) && value;
    public static DateTimeOffset? ValidateTlsException(bool trustServerCertificate, bool integratedSecurity,
        bool writes, bool worker, string? approval, string? expires, DateTimeOffset now)
    {
        if (!trustServerCertificate) return null;
        if (!integratedSecurity || writes || worker || string.IsNullOrWhiteSpace(approval) || approval.StartsWith("<") ||
            !DateTimeOffset.TryParseExact(expires, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var until) || until <= now || until > now.AddHours(24))
            throw new InvalidOperationException("SERVER_UAT_TLS_EXCEPTION_REJECTED");
        return until;
    }
    // The co-located SQL scope is shared by temporary and standing policy modes.
    private static void ValidateLocalSqlScope(SqlConnectionStringBuilder cs, string? login)
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Environment.MachineName, "VNSGNWAPP1", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(cs.DataSource, LocalSqlDataSource, StringComparison.OrdinalIgnoreCase) ||
            cs.InitialCatalog != DatabaseName || !cs.TrustServerCertificate || cs.IntegratedSecurity ||
            !SqlConnectionEncryptOption.Mandatory.Equals(cs.Encrypt) ||
            !string.IsNullOrEmpty(cs.FailoverPartner) || cs.MultiSubnetFailover ||
            !(string.Equals(login, "finlog_uat_api", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(login, "finlog_uat_worker", StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(cs.UserID, login, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(cs.Password) || cs.PersistSecurityInfo ||
            !string.IsNullOrEmpty(cs.AttachDBFilename))
            throw new InvalidOperationException("SERVER_UAT_LOCAL_SQL_SCOPE_REJECTED");
    }
    public static bool HasApprovalReference(string? approval) =>
        !string.IsNullOrWhiteSpace(approval) && !approval.TrimStart().StartsWith("<");

    // Short-lived exception remains available for the old diagnostic workflow.
    public static DateTimeOffset ValidateLocalSqlTls(SqlConnectionStringBuilder cs,
        string? login, string? approval, string? expires, DateTimeOffset now)
    {
        ValidateLocalSqlScope(cs, login);
        if (!HasApprovalReference(approval) ||
            !DateTimeOffset.TryParseExact(expires, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var until) || until <= now || until > now.AddHours(24))
            throw new InvalidOperationException("SERVER_UAT_LOCAL_SQL_TLS_REJECTED");
        return until;
    }
    // The deployment owner selects this local-only policy explicitly. Approval records
    // belong to change management, not startup validation. No certificate identity check.
    public static void ValidateStandingLocalSql(SqlConnectionStringBuilder cs, string? login, string? approval = null)
    {
        ValidateLocalSqlScope(cs, login);
    }
    public static int ValidateInternalHttpPort(bool enabled, string? host, string? configuredPort)
    {
        if (!enabled) return 80;
        if (!string.Equals(host, "VNSGNWAPP1.aap.intra.acer.com", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(configuredPort, out var port) || port is < 1 or > 65535 or 443)
            throw new InvalidOperationException("SERVER_UAT_HTTP_POLICY_REJECTED");
        return port;
    }
    public string HostName { get; }
    private readonly bool writesEnabled;
    public bool WritesEnabled => writesEnabled && IsCurrent;
    private ServerUatGuard(string serverName, string hostName, bool writesEnabled, string expectedLogin, DateTimeOffset? tlsExceptionUntil, DateTimeOffset? dependencyExceptionUntil, DateTimeOffset? localSqlTlsUntil, bool standingLocalSql, bool internalHttp, int httpPort, int httpsPort, DateTimeOffset? internalHttpBusinessUntil, bool standingHttpBusiness)
    { this.serverName = serverName; HostName = hostName; this.writesEnabled = writesEnabled; this.expectedLogin = expectedLogin; this.tlsExceptionUntil = tlsExceptionUntil; this.dependencyExceptionUntil = dependencyExceptionUntil; this.localSqlTlsUntil = localSqlTlsUntil; this.standingLocalSql = standingLocalSql; InternalHttp = internalHttp; HttpPort = httpPort; HttpsPort = httpsPort; this.internalHttpBusinessUntil = internalHttpBusinessUntil; this.standingHttpBusiness = standingHttpBusiness; }

    public static ServerUatGuard? Create(string environment, Func<string, string?> config, string connectionString, string storage)
    {
        var cs = new SqlConnectionStringBuilder(connectionString);
        var enabled = bool.TryParse(config("ServerUat:Enabled"), out var enabledValue) && enabledValue;
        if (environment != "UAT")
        {
            // RC01 supports the existing local workflow, not an arbitrary production database.
            if (enabled || environment != "Development" ||
                !string.Equals(cs.DataSource, @"(localdb)\MSSQLLocalDB", StringComparison.OrdinalIgnoreCase) ||
                cs.InitialCatalog is not ("FinanceLogistics_Dev_M1_Portal_Test" or "FinanceLogistics_Dev_M1_Test" or "FinanceLogistics_Dev") ||
                !cs.IntegratedSecurity || !string.IsNullOrEmpty(cs.AttachDBFilename))
                throw new InvalidOperationException("RC01_LOCAL_OR_EXPLICIT_UAT_REQUIRED");
            return null;
        }
        var expectedServer = config("ServerUat:SqlServerName");
        var expectedSource = config("ServerUat:SqlDataSource");
        var host = config("ServerUat:HostName");
        var login = config("ServerUat:ExpectedSqlLogin");
        var writes = Flag(config, "ServerUat:WritesEnabled");
        var worker = Flag(config, "ServerUat:WorkerEnabled");
        var approval = config("ServerUat:SecurityApprovalReference");
        if (worker && !writes) throw new InvalidOperationException("SERVER_UAT_DEPENDENCY_OR_WORKER_LOCKED");
        var standingLegacyRisk = Flag(config, "ServerUat:StandingLegacyRiskEnabled");
        var dependencyUntil = ValidateLegacyRisk(writes, approval, config("ServerUat:DependencyExceptionExpiresUtc"), DateTimeOffset.UtcNow, standingLegacyRisk);
        if (!writes && new[] { "ReactPilot:UploadsEnabled", "PoRelease:Enabled", "PoHandoff:DownloadEnabled", "NkHandoff:WritesEnabled" }.Any(k => Flag(config,k)))
            throw new InvalidOperationException("SERVER_UAT_FEATURE_FLAGS_INCONSISTENT");
        var internalHttp = Flag(config, "ServerUat:InternalHttpEnabled");
        var httpPort = ValidateInternalHttpPort(internalHttp, host, config("ServerUat:InternalHttpPort"));
        var httpsPort = ValidateHttpsPort(config("ServerUat:HttpsPort"));
        var httpBusiness = Flag(config, "ServerUat:InternalHttpBusinessEnabled");
        var standingHttpBusiness = Flag(config, "ServerUat:StandingHttpBusinessEnabled");
        var httpBusinessUntil = ValidateInternalHttpBusiness(internalHttp, httpBusiness, writes, worker,
            config("ServerUat:InternalHttpBusinessApprovalReference"), config("ServerUat:InternalHttpBusinessExpiresUtc"), DateTimeOffset.UtcNow, standingHttpBusiness);
        var exportEnabled = Flag(config, "PoExportHandoff:Enabled");
        var exportSubmission = Flag(config, "PoExportHandoff:SubmissionEnabled");
        if ((exportEnabled && (!writes || (internalHttp && !httpBusiness))) || (exportSubmission && !exportEnabled))
            throw new InvalidOperationException("SERVER_UAT_EXPORT_FEATURE_FLAGS_INCONSISTENT");
        var localSql = Flag(config, "ServerUat:LocalSqlTlsEnabled");
        var standingSql = Flag(config, "ServerUat:StandingLocalSqlEnabled");
        if (localSql && standingSql)
            throw new InvalidOperationException("SERVER_UAT_SQL_POLICY_CONFLICT");
        if (standingSql)
            ValidateStandingLocalSql(cs, login);
        var tlsApproval = config("ServerUat:TlsExceptionApprovalReference");
        var tlsExpires = config("ServerUat:TlsExceptionExpiresUtc");
        DateTimeOffset? localUntil = localSql ? ValidateLocalSqlTls(cs, login, tlsApproval, tlsExpires, DateTimeOffset.UtcNow) : null;
        var until = (localSql || standingSql) ? null : ValidateTlsException(cs.TrustServerCertificate, cs.IntegratedSecurity, writes, worker,
            tlsApproval, tlsExpires, DateTimeOffset.UtcNow);
        if (string.IsNullOrWhiteSpace(login) || login.StartsWith("<") || login.Equals("sa",StringComparison.OrdinalIgnoreCase) ||
            (!cs.IntegratedSecurity && (!string.Equals(cs.UserID,login,StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(cs.Password))) ||
            cs.PersistSecurityInfo)
            throw new InvalidOperationException("SERVER_UAT_RUNTIME_LOGIN_REQUIRED");
        if (!enabled || cs.InitialCatalog != DatabaseName || !string.Equals(expectedServer, TargetServerName, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(expectedSource) || !string.Equals(cs.DataSource, expectedSource, StringComparison.OrdinalIgnoreCase) ||
            cs.DataSource.Contains("localdb", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(cs.AttachDBFilename) ||
            !string.IsNullOrEmpty(cs.FailoverPartner) || !SqlConnectionEncryptOption.Mandatory.Equals(cs.Encrypt) ||
            string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.') ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Contains('*'))
            throw new InvalidOperationException("SERVER_UAT_CONFIG_REJECTED");
        if (!string.Equals(config("AllowedHosts"), host, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SERVER_UAT_ALLOWED_HOST_REQUIRED");
        RequireDirectory(storage, StorageRoot);
        return new(expectedServer!, host, writes, login, until, dependencyUntil, localUntil, standingSql, internalHttp, httpPort, httpsPort, httpBusinessUntil, httpBusiness && standingHttpBusiness);
    }
    public static void RequireDirectory(string path, string expected)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SERVER_UAT_PRIVATE_PATH_REQUIRED");
        for (DirectoryInfo? dir = new(expected); dir is not null; dir = dir.Parent)
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("SERVER_UAT_PRIVATE_DIRECTORY_INVALID");
    }
    // Plaintext HTTP does not protect credentials or financial data. Default is connectivity-only.
    // Standing mode is an explicit deployment-owner policy; authorization and transport protection
    // must be managed outside the application. It does not establish a secure transport.
    public static DateTimeOffset? ValidateInternalHttpBusiness(bool internalHttp, bool enabled, bool writes, bool worker,
        string? approval, string? expires, DateTimeOffset now, bool standing = false)
    {
        if (!enabled)
        {
            if (internalHttp && (writes || worker)) throw new InvalidOperationException("SERVER_UAT_HTTPS_REQUIRED_FOR_WRITES");
            return null;
        }
        if (!internalHttp) throw new InvalidOperationException("SERVER_UAT_HTTP_BUSINESS_APPROVAL_REQUIRED");
        if (standing) return null;
        if (!HasApprovalReference(approval) ||
            !DateTimeOffset.TryParseExact(expires, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var until) || until <= now || until > now.AddDays(7))
            throw new InvalidOperationException("SERVER_UAT_HTTP_BUSINESS_APPROVAL_REQUIRED");
        return until;
    }
    public static int ValidateHttpsPort(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return 443;
        if (!int.TryParse(configured, out var port) || port < 1 || port > 65535 || port == 80)
            throw new InvalidOperationException("SERVER_UAT_HTTPS_PORT_INVALID");
        return port;
    }
    public static bool AllowsEndpoint(bool internalHttp, int httpPort, bool https, string host, int? port, string expectedHost, int httpsPort = 443) =>
        string.Equals(host, expectedHost, StringComparison.OrdinalIgnoreCase) &&
        (internalHttp ? !https && (port ?? 80) == httpPort : https && (port ?? 443) == httpsPort);
    public bool AllowsHost(bool https, string host, int? port) => IsCurrent &&
        AllowsEndpoint(InternalHttp, HttpPort, https, host, port, HostName, HttpsPort);
    public async Task VerifyConnectionAsync(SqlConnection connection, CancellationToken ct)
    {
        if (!IsCurrent) throw new InvalidOperationException("SERVER_UAT_SECURITY_APPROVAL_EXPIRED");

        // Normalize only this application's SQL session on every open.
        // Keep SET in a separate parameterless batch so it survives the later parameterized command.
        await using (var sessionOptions = connection.CreateCommand())
        {
            sessionOptions.CommandTimeout = 15;
            sessionOptions.CommandText = "SET NUMERIC_ROUNDABORT OFF;";
            await sessionOptions.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = """
            IF DB_NAME()<>N'FinanceLogistics_UAT' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>0
                OR ISNULL(CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),0)<>14
                OR ISNULL(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),N'')<>@server
                OR NOT EXISTS(SELECT 1 FROM sys.databases WHERE database_id=DB_ID() AND compatibility_level=140)
                THROW 51000,'Server UAT SQL identity mismatch.',1;
            IF NOT EXISTS(SELECT 1 FROM cfg.UatDeployment WHERE DeploymentId=1 AND ReleaseMarker=@marker AND SqlServerName=@server)
                THROW 51000,'Server UAT deployment marker mismatch.',1;
            IF EXISTS(SELECT 1 FROM sec.LocalTestCredential WHERE UserId IS NOT NULL) OR EXISTS(SELECT 1 FROM sec.AppUser WHERE WindowsSid LIKE N'LOCALTEST:%')
                OR EXISTS(SELECT 1 FROM sec.AuthSession WHERE AuthenticationMethod='LOCAL')
                THROW 51000,'Local identity data forbidden on server.',1;
            IF ORIGINAL_LOGIN()<>@login OR SUSER_SNAME()<>@login OR USER_NAME() IN (N'dbo',N'guest')
                OR ISNULL(IS_SRVROLEMEMBER('sysadmin'),1)<>0 OR ISNULL(IS_SRVROLEMEMBER('securityadmin'),1)<>0
                OR ISNULL(IS_SRVROLEMEMBER('dbcreator'),1)<>0 OR ISNULL(IS_MEMBER('db_owner'),1)<>0
                OR ISNULL(IS_MEMBER('db_securityadmin'),1)<>0 OR ISNULL(IS_MEMBER('db_ddladmin'),1)<>0
                OR ISNULL(IS_MEMBER('db_datawriter'),1)<>0 OR ISNULL(IS_MEMBER('db_datareader'),1)<>0
                OR ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'CONTROL SERVER'),1)<>0
                OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CONTROL'),1)<>0
                THROW 51000,'Server UAT runtime login is wrong or privileged.',1;
            IF @localSql=1 AND (ISNULL(CONVERT(nvarchar(40),CONNECTIONPROPERTY('net_transport')),N'')<>N'Shared memory'
                OR ISNULL(CONVERT(nvarchar(40),CONNECTIONPROPERTY('auth_scheme')),N'')<>N'SQL'
                OR (@login=N'finlog_uat_api' AND (ISNULL(IS_MEMBER('fl_uat_api'),0)<>1 OR ISNULL(IS_MEMBER('fl_uat_worker'),1)<>0))
                OR (@login=N'finlog_uat_worker' AND (ISNULL(IS_MEMBER('fl_uat_worker'),0)<>1 OR ISNULL(IS_MEMBER('fl_uat_api'),1)<>0)))
                THROW 51000,'Local UAT SQL transport or role mismatch.',1;
            IF @diagnostic=1 AND (CONNECTIONPROPERTY('auth_scheme')<>N'KERBEROS'
                OR EXISTS(SELECT 1 FROM ingest.ImportBatch) OR EXISTS(SELECT 1 FROM ingest.StoredFile)
                OR EXISTS(SELECT 1 FROM ops.ProcessingJob))
                THROW 51000,'TLS diagnostic requires Kerberos and an empty UAT database.',1;
            IF (@@OPTIONS & 8192) = 8192
                THROW 51000,'SERVER_UAT_SQL_NUMERIC_ROUNDABORT_NOT_OFF',1;
            EXEC sys.sp_set_session_context @key=N'FinanceLogistics.ServerUat', @value=@marker;
            """;
        cmd.Parameters.AddWithValue("@server", serverName);
        cmd.Parameters.AddWithValue("@marker", ReleaseMarker);
        cmd.Parameters.AddWithValue("@login", expectedLogin);
        cmd.Parameters.AddWithValue("@diagnostic", DiagnosticTls);
        cmd.Parameters.AddWithValue("@localSql", LocalSqlTls);
        await cmd.ExecuteNonQueryAsync(ct);
    }
    // Static transaction-based methods retain the original LocalDB allowance. Server
    // sessions must have passed VerifyConnectionAsync using an explicitly enabled UAT host.
    public static string DatabasePredicate(bool portalOnly = false) =>
        "((ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1 AND " +
        (portalOnly ? "DB_NAME()=N'FinanceLogistics_Dev_M1_Portal_Test'" : "DB_NAME() IN (N'FinanceLogistics_Dev_M1_Test',N'FinanceLogistics_Dev_M1_Portal_Test')") +
        ") OR (ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=0 AND DB_NAME()=N'FinanceLogistics_UAT' AND " +
        "ISNULL(CONVERT(nvarchar(128),SESSION_CONTEXT(N'FinanceLogistics.ServerUat')),N'')=N'" + ReleaseMarker + "'))";
}

// EF identity and period readers use the same server guard on every opened connection.
public sealed class ServerUatConnectionInterceptor(ServerUatGuard guard) : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        guard.VerifyConnectionAsync((SqlConnection)connection, CancellationToken.None).GetAwaiter().GetResult();
    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default) =>
        guard.VerifyConnectionAsync((SqlConnection)connection, cancellationToken);
}
