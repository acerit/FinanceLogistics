using System.Data;
using System.Net;
using System.Security.Cryptography;
using FinanceLogistics.Api.Models;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Api.Services;

public interface ILocalTestAuthentication
{
    Task<bool> AuthenticateAsync(AppUser user, string password, CancellationToken ct);
    Task<bool> CanUseAsync(AppUser user, DateTime sessionStartedUtc, CancellationToken ct);
}

// Test identities are independent of corporate identities. A non-SID marker occupies the
// existing unique identifier column only for this isolated LocalDB test environment.
// Never use the marker as an AD SID or provision a directory/external identity for it.
public sealed class LocalTestAuthentication(bool enabled, bool development, string connection,
    IHttpContextAccessor http) : ILocalTestAuthentication
{
    public const string Marker = "LOCALTEST:";
    public const int Iterations = 600_000;
    private static readonly string[] Aliases = ["TEST.ITADMIN", "TEST.FINANCE", "TEST.LOGISTICS1000", "TEST.LOGISTICS6000"];
    public static bool IsReservedAlias(string alias) => alias.StartsWith("TEST.", StringComparison.OrdinalIgnoreCase);
    public static bool IsTestIdentity(AppUser user) => user.WindowsSid.StartsWith(Marker, StringComparison.OrdinalIgnoreCase);
    public static bool MatchesTestAlias(AppUser user, string alias) => user.IsActive && user.DirectoryAccount is null && user.Upn is null &&
        Aliases.Contains(alias, StringComparer.Ordinal) && user.WindowsSid == Marker + alias;
    private static bool ValidIdentity(AppUser user) => IsTestIdentity(user) && MatchesTestAlias(user, user.WindowsSid[Marker.Length..]);

    public static void ValidateConfiguration(bool enabled, bool development, string connection)
    {
        if (!enabled) return;
        var cs = new SqlConnectionStringBuilder(connection);
        if (!development || !cs.DataSource.Equals(@"(localdb)\MSSQLLocalDB", StringComparison.OrdinalIgnoreCase) ||
            cs.InitialCatalog != "FinanceLogistics_Dev_M1_Portal_Test" || !cs.IntegratedSecurity ||
            !string.IsNullOrEmpty(cs.AttachDBFilename))
            throw new InvalidOperationException("Local test authentication requires the isolated Development Portal LocalDB.");
    }
    public static bool IsLocalRequest(HttpContext? context) => context is not null && context.Request.IsHttps &&
        context.Request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && context.Request.Host.Port == 7245 &&
        context.Connection.LocalPort == 7245 && context.Connection.RemoteIpAddress is IPAddress remote && IPAddress.IsLoopback(remote) &&
        context.Connection.LocalIpAddress is IPAddress local && IPAddress.IsLoopback(local) &&
        !context.Request.Headers.Keys.Any(k => k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase) || k.Equals("Forwarded", StringComparison.OrdinalIgnoreCase));

    private bool Allowed(AppUser user) => enabled && development && ValidIdentity(user) && IsLocalRequest(http.HttpContext);
    public static bool VerifyPassword(string password, byte[] salt, byte[] hash)
    {
        if (password.Length is < 1 or > 1024 || salt.Length != 32 || hash.Length != 32) return false;
        byte[] candidate = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        try { return CryptographicOperations.FixedTimeEquals(candidate, hash); }
        finally { CryptographicOperations.ZeroMemory(candidate); }
    }
    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        ValidateConfiguration(enabled, development, connection);
        var c = new SqlConnection(connection);
        try
        {
            await c.OpenAsync(ct);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1 THROW 51000,'Wrong local identity database.',1;";
            await cmd.ExecuteNonQueryAsync(ct);
            return c;
        }
        catch { await c.DisposeAsync(); throw; }
    }
    private static void IdentityParameters(SqlCommand cmd, AppUser user)
    {
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = user.UserId;
        cmd.Parameters.Add("@marker", SqlDbType.NVarChar, 184).Value = user.WindowsSid;
    }
    // Serialize attempts on the credential row. No password or hash is logged or audited.
    public async Task<bool> AuthenticateAsync(AppUser user, string password, CancellationToken ct)
    {
        if (!Allowed(user) || password.Length is < 1 or > 1024) return false;
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        IdentityParameters(cmd, user);
        cmd.CommandText = """
            SELECT l.Salt,l.PasswordHash,l.FailedAttempts,l.LockoutUntilUtc,SYSUTCDATETIME()
            FROM sec.LocalTestCredential l WITH(UPDLOCK,HOLDLOCK)
            JOIN sec.AppUser u ON u.UserId=l.UserId
            WHERE u.UserId=@id AND u.WindowsSid=@marker AND u.Upn IS NULL AND u.IsActive=1
              AND l.ExpiresAtUtc>SYSUTCDATETIME()
              AND NOT EXISTS(SELECT 1 FROM sec.DirectoryAccount d WHERE d.UserId=u.UserId)
              AND NOT EXISTS(SELECT 1 FROM sec.ExternalIdentity e WHERE e.UserId=u.UserId);
            """;
        byte[] salt, hash; int failures; DateTime? locked; DateTime now;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            salt = (byte[])reader[0]; hash = (byte[])reader[1]; failures = reader.GetInt32(2);
            locked = reader.IsDBNull(3) ? null : reader.GetDateTime(3); now = reader.GetDateTime(4);
        }
        if (locked is DateTime until && until > now) return false;
        if (locked is not null) failures = 0;
        var ok = VerifyPassword(password, salt, hash);
        failures = ok ? 0 : Math.Min(failures + 1, 5);
        cmd.CommandText = """
            UPDATE sec.LocalTestCredential SET FailedAttempts=@failures,
                LockoutUntilUtc=CASE WHEN @failures>=5 THEN DATEADD(minute,15,SYSUTCDATETIME()) ELSE NULL END
            WHERE UserId=@id;
            """;
        cmd.Parameters.Add("@failures", SqlDbType.Int).Value = failures;
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Local test credential update failed.");
        await tx.CommitAsync(ct);
        return ok;
    }
    // Checked for both JWT and cookie resume, including after password reset or expiry.
    public async Task<bool> CanUseAsync(AppUser user, DateTime sessionStartedUtc, CancellationToken ct)
    {
        if (!Allowed(user)) return false;
        await using var c = await OpenAsync(ct);
        using var cmd = c.CreateCommand(); IdentityParameters(cmd, user);
        cmd.Parameters.Add("@started", SqlDbType.DateTime2).Value = sessionStartedUtc;
        cmd.CommandText = """
            SELECT COUNT(*) FROM sec.LocalTestCredential l JOIN sec.AppUser u ON u.UserId=l.UserId
            WHERE u.UserId=@id AND u.WindowsSid=@marker AND u.Upn IS NULL AND u.IsActive=1
              AND l.ExpiresAtUtc>SYSUTCDATETIME() AND l.ChangedAtUtc<=@started
              AND NOT EXISTS(SELECT 1 FROM sec.DirectoryAccount d WHERE d.UserId=u.UserId)
              AND NOT EXISTS(SELECT 1 FROM sec.ExternalIdentity e WHERE e.UserId=u.UserId);
            """;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }
}
