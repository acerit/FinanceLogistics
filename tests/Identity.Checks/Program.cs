using FinanceLogistics.Api.Configuration;
using FinanceLogistics.Api.Contracts;
using FinanceLogistics.Api.Models;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using System.Net;

// Executable checks with fake storage/directory. These do not certify AD connectivity or SQL schema execution.
var passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception("FAILED: " + description);
    Console.WriteLine("PASS: " + description); passed++;
}
var store = new FakeStore();
var user = store.User;
var logistics1000 = AccessRules.Profile(user, ["1000", "6000"])!;
var source1000 = new SourceAccess("NK_1000", "SITE_1000", "LOGISTICS", ["1000"], true);
var source6000 = new SourceAccess("NK_6000", "SITE_6000", "LOGISTICS", ["6000"], true);
var po = new SourceAccess("PO_UPDATED", "FINANCE_SHARED", "FINANCE", ["1000", "6000"], true);
Check(AccessRules.CanAccessSource(logistics1000, source1000, "upload"), "Logistics 1000 can upload its source");
Check(!AccessRules.CanAccessSource(logistics1000 with { Sites = ["1000", "6000"] }, source1000), "Dual-site Logistics-only assignment fails closed");
Check(!AccessRules.CanAccessSource(logistics1000, source6000), "Logistics 1000 cannot read site 6000");
Check(!AccessRules.CanAccessSource(logistics1000, po), "Logistics cannot access PO even when one site matches");
Check(!AccessRules.CanAccessSource(logistics1000, source1000 with { Sites = ["1000", "6000"] }), "Multi-site scope needs every site");
Check(!AccessRules.CanAccessSource(logistics1000, source1000 with { Sites = [] }), "An empty scope does not grant access");
Check(!AccessRules.CanAccessSource(logistics1000, source1000 with { IsActive = false }), "Disabled source is rejected");
Check(!AccessRules.CanAccessSource(logistics1000, source1000, "delete"), "Unknown action is denied");
user.Roles = [new() { RoleCode = "SYSTEM_ADMIN" }];
var admin = AccessRules.Profile(user, ["1000", "6000"])!;
Check(admin.Roles.SequenceEqual(["SYSTEM_ADMIN"]) && admin.Permissions.Length == 9 && admin.Sites.Length == 2, "Admin-only receives all nine permissions and both sites");
foreach (var operation in new[] { "read", "upload", "confirm" })
    Check(new[] { po, source1000, source6000 }.All(s => AccessRules.CanAccessSource(admin, s, operation)), "Admin all source families: " + operation);
var catalog = new[] { "PO_UPDATED", "PO_EXPORT", "AP_REPORT", "RECEIPT_APPLICATION", "SUPPLIER_PAYMENT_REGISTER", "EX_VND", "EX_USD" }
    .Select(code => po with { SourceCode = code })
    .Concat(new[] { "NK_1000", "XK_1000", "OTHER_IMPORT_1000", "OTHER_EXPORT_1000", "PIN_TEST_1000" }.Select(code => source1000 with { SourceCode = code }))
    .Concat(new[] { "NK_6000", "XK_6000", "OTHER_IMPORT_6000", "OTHER_EXPORT_6000" }.Select(code => source6000 with { SourceCode = code })).ToArray();
var financeOnly = AccessRules.Profile(new AppUser { IsActive = true, Roles = [new() { RoleCode = "FINANCE" }] }, ["1000", "6000"])!;
var logistics6000 = logistics1000 with { Sites = ["6000"] };
foreach (var operation in new[] { "read", "upload", "confirm" })
    Check(catalog.Count(s => AccessRules.CanAccessSource(admin, s, operation)) == 16 &&
        catalog.Count(s => AccessRules.CanAccessSource(financeOnly, s, operation)) == 16 &&
        catalog.Count(s => AccessRules.CanAccessSource(logistics1000, s, operation)) == 5 &&
        catalog.Count(s => AccessRules.CanAccessSource(logistics6000, s, operation)) == 4, "16/16/5/4 authorization matrix " + operation);
foreach (var operation in new[] { "read", "upload", "confirm" })
{
    var export = po with { SourceCode = "PO_EXPORT" };
    Check(!AccessRules.CanAccessSource(logistics1000, export, operation) && !AccessRules.CanAccessSource(logistics6000, export, operation), "Both Logistics sites denied PO_EXPORT: " + operation);
    Check(!AccessRules.CanAccessSource(admin, export with { IsActive = false }, operation), "Inactive PO_EXPORT denied even to admin: " + operation);
}
Check(!financeOnly.Permissions.Contains("access.manage"), "Finance cannot manage accounts");
Check(!AccessRules.CanAccessSource(admin, source1000 with { SourceCode = "LOGISTICS_1000" }), "Legacy source blocked even if catalog active");
Check(!AccessRules.CanAccessSource(admin, source1000 with { IsActive = false }), "Admin cannot access inactive source");
Check(!AccessRules.CanAccessSource(admin, source1000, "delete"), "Admin cannot bypass operation whitelist");
Check(!AccessRules.CanAccessSource(admin with { Permissions = [] }, po), "Admin missing operation permission denied");
user.Roles = [new() { RoleCode = "LOGISTICS" }, new() { RoleCode = "FINANCE" }];
Check(AccessRules.Profile(user, ["1000", "6000"]) is null, "Mixed Logistics and Finance fails closed");
user.Roles = [new() { RoleCode = "FINANCE" }, new() { RoleCode = "SYSTEM_ADMIN" }];
var finance = AccessRules.Profile(user, ["1000", "6000"])!;
Check(finance.Roles.Length == 2 && finance.Sites.Length == 2 && AccessRules.CanAccessSource(finance, po), "Multiple roles retained; Finance covers active sites");
user.IsActive = false;
Check(AccessRules.Profile(user, ["1000"]) is null, "Disabled user cannot obtain an active profile");
user.IsActive = true; user.Roles = [new() { RoleCode = "LOGISTICS" }];

var directory = new FakeDirectory();
var settings = new IdentitySettings {
    Issuer = "CheckIssuer", Audience = "CheckAudience",
    SigningKeyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    AccessTokenMinutes = 10, SessionMinutes = 120
};
var service = new AuthService(store, directory, new TokenService(settings, TimeProvider.System), settings, TimeProvider.System);
var login = await service.LoginAsync(new() { Username = " SAMPLE ", Password = " exact password " }, null, "check", default);
Check(directory.LastPassword == " exact password ", "Password reaches AD adapter without trimming");
Check(store.LastAlias == "SAMPLE", "Username alias is normalized without deleting domain suffixes");
Check((await service.ResumeAsync(login.SessionCookie, default)).User.UserId == "7", "Session cookie restores the same app user");
Check(SessionSecrets.TryRead(login.SessionCookie, out var sessionId, out var hash) && hash.Length == 32, "Session secret is represented by a 32-byte hash");
Check(!SessionSecrets.Matches(hash, RandomNumberGenerator.GetBytes(32)), "Wrong session secret is rejected");
Check(await service.ValidateAccessAsync(sessionId, "999", default) is null, "JWT subject must belong to its server session");
user.Sites = [new() { UserId = 7, SiteCode = "6000" }];
var changed = await service.ValidateAccessAsync(sessionId, "7", default);
Check(changed!.Sites.SequenceEqual(["6000"]), "Existing JWT uses the current database site assignment");
user.IsActive = false;
Check(await service.ValidateAccessAsync(sessionId, "7", default) is null, "Disabling account blocks an already-issued token on next request");
user.IsActive = true;
await service.LogoutAsync(login.SessionCookie, "check", default);
Check(await service.ValidateAccessAsync(sessionId, "7", default) is null, "Logout revokes the server session, including already-issued tokens");
try { await service.ResumeAsync(login.SessionCookie, default); Check(false, "Revoked session must fail"); }
catch (IdentityFault e) { Check(e.Status == 401, "Revoked cookie cannot restore a session"); }
directory.Valid = false;
try { await service.LoginAsync(new() { Username = "SAMPLE", Password = "wrong" }, null, "check", default); Check(false, "Wrong credentials must fail"); }
catch (IdentityFault e) { Check(e.Code == "INVALID_CREDENTIALS", "Invalid AD credentials are rejected"); }
Check(store.Sessions.Count == 1, "Failed login does not create a session");
// UAT05A local tests exercise the real hash and request gate; DB lockout is integration-tested separately.
const string localConnection = "Data Source=(localdb)\\MSSQLLocalDB;Initial Catalog=FinanceLogistics_Dev_M1_Portal_Test;Integrated Security=True;";
LocalTestAuthentication.ValidateConfiguration(true, true, localConnection);
void RejectConfig(bool development, string connectionString, string label)
{
    try { LocalTestAuthentication.ValidateConfiguration(true, development, connectionString); }
    catch (InvalidOperationException) { Check(true, label); return; }
    Check(false, label);
}
RejectConfig(false, localConnection, "Local authentication cannot enable outside Development");
RejectConfig(true, localConnection.Replace("Portal_Test", "Test"), "Wrong database configuration rejected");
RejectConfig(true, localConnection.Replace("(localdb)\\MSSQLLocalDB", "SQLSERVER"), "Non-LocalDB rejected");
var context = new DefaultHttpContext();
context.Request.Scheme = "https"; context.Request.Host = new HostString("localhost", 7245);
context.Connection.LocalPort = 7245; context.Connection.LocalIpAddress = IPAddress.Loopback; context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
Check(LocalTestAuthentication.IsLocalRequest(context), "Direct HTTPS loopback allowed");
context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
Check(!LocalTestAuthentication.IsLocalRequest(context), "Forwarded request rejected"); context.Request.Headers.Clear();
context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
Check(!LocalTestAuthentication.IsLocalRequest(context), "Remote request rejected"); context.Connection.RemoteIpAddress = IPAddress.Loopback;
context.Request.Scheme = "http"; Check(!LocalTestAuthentication.IsLocalRequest(context), "HTTP rejected"); context.Request.Scheme = "https";
context.Request.Host = new HostString("localhost", 443); Check(!LocalTestAuthentication.IsLocalRequest(context), "Wrong port rejected");
var salt = RandomNumberGenerator.GetBytes(32);
var localPasswordHash = Rfc2898DeriveBytes.Pbkdf2(" synthetic password ", salt, LocalTestAuthentication.Iterations, HashAlgorithmName.SHA256, 32);
Check(LocalTestAuthentication.VerifyPassword(" synthetic password ", salt, localPasswordHash), "Local PBKDF2 password verifies exactly");
Check(!LocalTestAuthentication.VerifyPassword("synthetic password", salt, localPasswordHash), "Local password whitespace preserved");
Check(!LocalTestAuthentication.VerifyPassword("wrong", salt, localPasswordHash), "Wrong local password rejected");
var localStore = new FakeStore(); localStore.Alias = "TEST.ITADMIN";
localStore.User.WindowsSid = "LOCALTEST:TEST.ITADMIN"; localStore.User.DirectoryAccount = null;
localStore.User.Roles = [new() { RoleCode = "SYSTEM_ADMIN" }]; localStore.User.Sites = [];
var fakeLocal = new FakeLocal(); var localDirectory = new FakeDirectory();
var localService = new AuthService(localStore, localDirectory, new TokenService(settings, TimeProvider.System), settings, TimeProvider.System, fakeLocal);
var localRequest = new LoginRequest { Username = "test.itadmin", Password = "synthetic password" };
async Task RejectLocal(string name)
{
    try { await localService.LoginAsync(localRequest, null, "check", default); }
    catch (IdentityFault e) when (e.Code == "INVALID_CREDENTIALS") { Check(true, name); return; }
    Check(false, name);
}
await RejectLocal("Local default off");
Check(fakeLocal.Calls == 0 && localDirectory.LastPassword is null, "Disabled local never falls back to AD");
settings.LocalTestEnabled = true;
localStore.User.DirectoryAccount = new() { UserId = 7, DirectoryKey = "TEST", SamAccountName = "sample" };
await RejectLocal("AD-linked identity cannot use local password"); localStore.User.DirectoryAccount = null;
localStore.User.WindowsSid = "S-1-5-21-1-2-3-1001";
await RejectLocal("Real SID cannot use reserved local alias"); localStore.User.WindowsSid = "LOCALTEST:TEST.ITADMIN";
fakeLocal.Valid = false; await RejectLocal("Local verification rejection creates no session"); fakeLocal.Valid = true;
var localLogin = await localService.LoginAsync(localRequest, null, "check", default);
Check(localLogin.Response.User.Username == "test.itadmin" && localStore.Sessions.Count == 1 && localStore.Sessions.Values.Single().AuthenticationMethod == "LOCAL", "Dedicated local identity receives normal server session");
Check(localDirectory.LastPassword is null && localLogin.Response.User.Permissions.Length == 9, "Local admin is never authenticated through AD");
SessionSecrets.TryRead(localLogin.SessionCookie, out var localSessionId, out _);
Check(await localService.ValidateAccessAsync(localSessionId, "7", default) is not null, "Local session revalidated");
settings.LocalTestEnabled = false;
Check(await localService.ValidateAccessAsync(localSessionId, "7", default) is null, "Switch off blocks already issued local JWT");
try { await localService.ResumeAsync(localLogin.SessionCookie, default); Check(false, "Switch off blocks cookie resume"); } catch (IdentityFault e) { Check(e.Status == 401, "Switch off blocks cookie resume"); }
settings.LocalTestEnabled = true; fakeLocal.Valid = false;
Check(await localService.ValidateAccessAsync(localSessionId, "7", default) is null, "Expired or reset credential blocks session");
fakeLocal.Valid = true; localStore.User.IsActive = false;
Check(await localService.ValidateAccessAsync(localSessionId, "7", default) is null, "Disabled local account blocks session");
localStore.User.IsActive = true; await localService.LogoutAsync(localLogin.SessionCookie, "check", default);
Check(await localService.ValidateAccessAsync(localSessionId, "7", default) is null, "Local logout revokes token");
Console.WriteLine("UAT05A_IDENTITY_OFFLINE_PASS");
Console.WriteLine($"Completed {passed} checks.");
// No real DB access: validate deny-by-default server configuration and predicate shape.
Func<string, string?> empty = _ => null;
const string localCs = @"Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=FinanceLogistics_Dev_M1_Portal_Test;Integrated Security=True;Encrypt=False;";
if (FinanceLogistics.Infrastructure.Imports.ServerUatGuard.Create("Development",empty,localCs,@"D:\dummy") is not null)
    throw new Exception("Unexpected LocalDB UAT activation");
foreach (var env in new[] { "UAT", "Production", "Staging" })
{
    var rejected = false;
    try { FinanceLogistics.Infrastructure.Imports.ServerUatGuard.Create(env,empty,localCs,@"D:\dummy"); }
    catch (InvalidOperationException) { rejected = true; }
    if (!rejected) throw new Exception("Environment should reject local connection: " + env);
}
if (!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.DatabasePredicate(true).Contains("SESSION_CONTEXT") ||
    FinanceLogistics.Infrastructure.Imports.ServerUatGuard.DatabasePredicate(true).Contains("FinanceLogistics_Dev_M1_Test'"))
    throw new Exception("Portal guard broadened unexpectedly");
Console.WriteLine("RC01_SERVER_GUARD_OFFLINE_PASS");
var now = DateTimeOffset.UtcNow;
var expiration = now.AddHours(2).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
if (FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateTlsException(false,false,true,true,null,null,now) is not null ||
    FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateTlsException(true,true,false,false,"TEST-ONLY",expiration,now) is null)
    throw new Exception("TLS strict/diagnostic positive checks failed");
foreach (var attempt in new[] { (false,false,false,"TEST-ONLY",expiration), (true,true,false,"TEST-ONLY",expiration),
    (true,false,true,"TEST-ONLY",expiration), (true,false,false,"",expiration),
    (true,false,false,"TEST-ONLY",now.AddMinutes(-1).ToString("O")), (true,false,false,"TEST-ONLY",now.AddHours(25).ToString("O")) })
{
    var refused = false;
    try { FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateTlsException(true,attempt.Item1,attempt.Item2,attempt.Item3,attempt.Item4,attempt.Item5,now); }
    catch (InvalidOperationException) { refused = true; }
    if (!refused) throw new Exception("Invalid TLS exception was accepted");
}
Console.WriteLine("RC02_TLS_POLICY_OFFLINE_PASS");
var riskNow = DateTimeOffset.UtcNow;
var riskExpiry = riskNow.AddDays(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
if (FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateLegacyRisk(false, null, null, riskNow) is not null ||
    FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateLegacyRisk(true, "OFFLINE-TEST-ONLY", riskExpiry, riskNow) is null)
    throw new Exception("Legacy approval positive test failed");
foreach (var risk in new[] { ("",riskExpiry), ("<placeholder>",riskExpiry), ("OFFLINE-TEST-ONLY","invalid"),
    ("OFFLINE-TEST-ONLY",riskNow.AddSeconds(-1).ToString("O")), ("OFFLINE-TEST-ONLY",riskNow.AddDays(8).ToString("O")) })
{
    var rejected = false;
    try { FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateLegacyRisk(true,risk.Item1,risk.Item2,riskNow); }
    catch (InvalidOperationException) { rejected = true; }
    if (!rejected) throw new Exception("Invalid legacy dependency approval accepted");
}
Console.WriteLine("RC02_LEGACY_RISK_POLICY_OFFLINE_PASS");
const string internalHost = "VNSGNWAPP1.aap.intra.acer.com";
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(false,80,true,internalHost,null, expectedHost: internalHost), "HTTPS default allowed");
Check(!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(false,80,false,internalHost,80, expectedHost: internalHost), "HTTP rejected by default");
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(false,80,true,internalHost,8443,internalHost,8443), "Explicit alternate HTTPS port accepted");
Check(!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(false,80,true,internalHost,443,internalHost,8443), "Alternate HTTPS policy rejects 443");
Check(!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(false,80,false,internalHost,8443,internalHost,8443), "Alternate HTTPS port rejects plaintext");
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(true,80,false,internalHost,null, expectedHost: internalHost), "Exact HTTP host/port accepted by policy");
Check(!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(true,8088,false,internalHost,null, expectedHost: internalHost), "Wrong port rejected");
Check(!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(true,80,false,"other.example.com",80, expectedHost: internalHost), "Wrong host rejected");
Check(!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.AllowsEndpoint(true,80,true,internalHost,443, expectedHost: internalHost), "Wrong scheme rejected");
Check(!FinanceLogistics.Infrastructure.Imports.ServerUatGuard.HasApprovalReference("<pending>"), "Placeholder approval rejected");
var secureCookiePolicy = new SessionCookiePolicy(false);
var internalCookiePolicy = new SessionCookiePolicy(true);
Check(secureCookiePolicy.Name == "__Host-fl-session" && secureCookiePolicy.Secure && secureCookiePolicy.Path == "/", "Default HTTPS session unchanged");
Check(internalCookiePolicy.Name != secureCookiePolicy.Name && !internalCookiePolicy.Secure && internalCookiePolicy.Path == "/api/auth", "Explicit HTTP session has separate name and restricted path");
var httpNow = DateTimeOffset.UtcNow;
var httpExpiry = httpNow.AddDays(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpBusiness(true,false,false,false,null,null,httpNow) is null, "HTTP shell remains locked");
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpBusiness(true,true,true,true,"OFFLINE-TEST-ONLY",httpExpiry,httpNow) is not null, "Explicit bounded HTTP exception permits UAT business candidate");
foreach (var httpAttempt in new[] {(true,false,true,false,"OFFLINE-TEST-ONLY",httpExpiry), (true,true,true,true,"<pending>",httpExpiry), (true,true,true,true,"OFFLINE-TEST-ONLY",httpNow.AddSeconds(-1).ToString("O")), (false,true,true,true,"OFFLINE-TEST-ONLY",httpExpiry)})
{
    var refused = false;
    try { FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpBusiness(httpAttempt.Item1,httpAttempt.Item2,httpAttempt.Item3,httpAttempt.Item4,httpAttempt.Item5,httpAttempt.Item6,httpNow); }
    catch (InvalidOperationException) { refused = true; }
    Check(refused,"Invalid HTTP business exception rejected");
}
// Standing policies are explicit and independent. Old bounded checks above remain unchanged.
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateLegacyRisk(true,null,null,httpNow,standing:true) is null, "Explicit standing legacy policy does not expire");
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpBusiness(true,true,true,true,null,null,httpNow,standing:true) is null, "Explicit standing HTTP policy does not expire");
foreach (var standingAttempt in new[] { (false,true,true,true), (true,false,true,true) })
{
    var refused = false;
    try { FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpBusiness(standingAttempt.Item1,standingAttempt.Item2,standingAttempt.Item3,standingAttempt.Item4,null,null,httpNow,standing:true); }
    catch (InvalidOperationException) { refused = true; }
    Check(refused, "Standing policy still rejects incompatible transport or disabled business writes");
}
Console.WriteLine("INTERNAL_HTTP_POLICY_OFFLINE_CHECKS_PASS");
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpPort(false, null, null) == 80,
    "HTTPS remains default with no HTTP configuration");
Check(FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpPort(true, internalHost, "8089") == 8089,
    "Explicit HTTP port needs no reference string");
foreach (var invalidHttp in new (string? Host, string? Port)[] { ("other.example.com", "8089"), (internalHost, null),
    (internalHost, "0"), (internalHost, "443"), (internalHost, "65536"), (internalHost, "invalid") })
{
    var rejected = false;
    try { FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateInternalHttpPort(true, invalidHttp.Host, invalidHttp.Port); }
    catch (InvalidOperationException) { rejected = true; }
    Check(rejected, "Invalid HTTP scope still rejected");
}
var badLocalScopeRejected = false;
try
{
    FinanceLogistics.Infrastructure.Imports.ServerUatGuard.ValidateStandingLocalSql(
        new Microsoft.Data.SqlClient.SqlConnectionStringBuilder("Server=wrong;Database=wrong;Integrated Security=True"), "finlog_uat_api");
}
catch (InvalidOperationException ex) when (ex.Message == "SERVER_UAT_LOCAL_SQL_SCOPE_REJECTED") { badLocalScopeRejected = true; }
Check(badLocalScopeRejected, "Standing SQL without reference still rejects invalid scope");
Console.WriteLine("SIMPLIFIED_CONFIG_POLICY_OFFLINE_PASS");

sealed class FakeLocal : ILocalTestAuthentication
{
    public bool Valid { get; set; } = true;
    public int Calls { get; private set; }
    public Task<bool> AuthenticateAsync(AppUser user, string password, CancellationToken ct) { Calls++; return Task.FromResult(Valid); }
    public Task<bool> CanUseAsync(AppUser user, DateTime sessionStartedUtc, CancellationToken ct) => Task.FromResult(Valid);
}
sealed class FakeDirectory : IAdAuthenticator
{
    public string? LastPassword { get; private set; }
    public bool Valid { get; set; } = true;
    public bool Validate(AppUser user, string password) { LastPassword = password; return Valid; }
}
sealed class FakeStore : IIdentityStore
{
    public AppUser User { get; } = new() {
        UserId = 7, WindowsSid = "S-1-5-21-1-2-3-1001", DisplayName = "Synthetic Test User", IsActive = true,
        DirectoryAccount = new() { UserId = 7, DirectoryKey = "TEST", SamAccountName = "sample" },
        Roles = [new() { UserId = 7, RoleCode = "LOGISTICS" }], Sites = [new() { UserId = 7, SiteCode = "1000" }]
    };
    public Dictionary<Guid, AuthSession> Sessions { get; } = new();
    public string? LastAlias { get; private set; }
    public string Alias { get; set; } = "SAMPLE";
    public Task<AppUser?> FindUserByAliasAsync(string alias, CancellationToken ct) { LastAlias = alias; return Task.FromResult<AppUser?>(alias == Alias ? User : null); }
    public Task<AppUser?> FindUserAsync(long id, CancellationToken ct) => Task.FromResult<AppUser?>(id == User.UserId ? User : null);
    public Task<string[]> ActiveSitesAsync(CancellationToken ct) => Task.FromResult<string[]>(["1000", "6000"]);
    public Task<AuthSession?> FindSessionAsync(Guid id, CancellationToken ct) => Task.FromResult(Sessions.GetValueOrDefault(id));
    public Task StartSessionAsync(AuthSession session, Guid? previousId, string correlationId, CancellationToken ct) {
        if (previousId is Guid previous && Sessions.TryGetValue(previous, out var old)) old.RevokedAtUtc = DateTime.UtcNow;
        session.User = User; Sessions.Add(session.SessionId, session); return Task.CompletedTask;
    }
    public Task RevokeSessionAsync(Guid id, string correlationId, CancellationToken ct) {
        if (Sessions.TryGetValue(id, out var session)) session.RevokedAtUtc = DateTime.UtcNow;
        return Task.CompletedTask;
    }
    public Task AuditFailureAsync(long? userId, string eventCode, string correlationId, CancellationToken ct) => Task.CompletedTask;
    public Task<SourceAccess[]> SourcesAsync(CancellationToken ct) => Task.FromResult<SourceAccess[]>([]);
}
