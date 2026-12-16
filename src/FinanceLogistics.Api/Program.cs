using FinanceLogistics.Infrastructure.Imports;
using System.Threading.RateLimiting;
using FinanceLogistics.Api.Configuration;
using FinanceLogistics.Api.Contracts;
using FinanceLogistics.Api.Data;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using FinanceLogistics.Infrastructure.Periods;
using FinanceLogistics.Infrastructure.FinanceSources;
using FinanceLogistics.Infrastructure.LogisticsNk;

var builder = WebApplication.CreateBuilder(args);
if (!OperatingSystem.IsWindows())
    throw new PlatformNotSupportedException("This AD adapter targets a Windows/IIS environment.");

if (builder.Environment.IsEnvironment("UAT"))
    builder.Configuration.AddJsonFile(ServerUatGuard.ConfigurationFile("API"), optional: false, reloadOnChange: false);
var settings = builder.Configuration.GetSection("Identity").Get<IdentitySettings>() ?? new();
settings.Validate();
if (settings.AuthenticationMode == "SamlPilot" &&
    !builder.Environment.IsDevelopment() &&
    !builder.Environment.IsStaging() &&
    !builder.Environment.IsEnvironment("UAT"))
{
    throw new InvalidOperationException(
        "SamlPilot is allowed only in Development, Staging or UAT.");
}

if (Environment.Version < new Version(10, 0, 16))
{
    throw new InvalidOperationException(
        "Update to .NET runtime 10.0.16 or newer before starting FinanceLogistics.");
}
builder.Services.AddSingleton<SamlProtocol>();
builder.Services.AddScoped<SamlSignInService>();
var connection = builder.Configuration.GetConnectionString("FinanceLogistics");
if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("Configure the FinanceLogistics connection string.");
LocalTestAuthentication.ValidateConfiguration(settings.LocalTestEnabled, builder.Environment.IsDevelopment(), connection);
var storage = builder.Configuration["PoImport:StorageRoot"] ?? throw new InvalidOperationException("Configure PoImport:StorageRoot.");
var serverUat = ServerUatGuard.Create(builder.Environment.EnvironmentName, key => builder.Configuration[key], connection, storage);
if (serverUat is not null)
{
    if (settings.LocalTestEnabled || settings.AuthenticationMode != "Ldap" ||
        settings.Issuer != "FinanceLogistics.ServerUat.Identity" || settings.Audience != "FinanceLogistics.ServerUat")
        throw new InvalidOperationException("SERVER_UAT_IDENTITY_CONFIG_REJECTED");
    if (serverUat.InternalHttp && settings.SamlEnabled)
        throw new InvalidOperationException("HTTP_SAML_NOT_SUPPORTED");
    ServerUatGuard.RequireDirectory(settings.KeyRingPath, ServerUatGuard.KeyRoot);
    // Before opening any listener or starting background work, require the actual target DB.
    await using var probe = await new PoDatabase(connection, serverUat).OpenAsync(CancellationToken.None);
}
var keyPath = Path.GetFullPath(settings.KeyRingPath);
var wwwroot = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "wwwroot"));
if (keyPath.Equals(wwwroot, StringComparison.OrdinalIgnoreCase) || keyPath.StartsWith(wwwroot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Keep the Data Protection key ring outside wwwroot.");
Directory.CreateDirectory(keyPath);
builder.Services.AddDataProtection().SetApplicationName("FinanceLogistics.Identity.V1")
    .PersistKeysToFileSystem(new DirectoryInfo(keyPath)).ProtectKeysWithDpapi();

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new SessionCookiePolicy(serverUat?.InternalHttp == true));
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<PoTrustedReviewToken>();
builder.Services.AddScoped<FinanceLogistics.Infrastructure.Imports.Handoff.SqlPoControlledRelease>();
builder.Services.AddDbContext<IdentityDbContext>(o => {
    o.UseSqlServer(connection, sql => sql.UseCompatibilityLevel(140));
    if (serverUat is not null) o.AddInterceptors(new ServerUatConnectionInterceptor(serverUat));
});
builder.Services.AddPoPeriodQueries(connection, serverUat);
builder.Services.AddPoImports(connection, storage, serverUat);
builder.Services.AddSingleton<INkWorkbookVerifier,NkApiWorkbookVerifier>();
builder.Services.AddNkSourceImports();
builder.Services.AddFinanceSourceImports();
builder.Services.AddScoped<IIdentityStore, IdentityStore>();
builder.Services.AddScoped<IAdAuthenticator, AdAuthenticator>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ILocalTestAuthentication>(sp => new LocalTestAuthentication(settings.LocalTestEnabled, builder.Environment.IsDevelopment(), connection, sp.GetRequiredService<IHttpContextAccessor>()));
builder.Services.AddScoped<AuthService>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddScoped<SessionCsrfFilter>();

builder.Services.AddAntiforgery(o => {
    o.HeaderName = "X-CSRF-TOKEN";
    // HTTP is an explicit, approved internal profile; never weaken the HTTPS default.
    var httpOnly = serverUat?.InternalHttp == true;
    o.Cookie.Name = httpOnly ? "fl-internal-csrf" : "__Host-fl-csrf";
    o.Cookie.HttpOnly = true; o.Cookie.SecurePolicy = httpOnly ? CookieSecurePolicy.None : CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.Path = "/";
});
builder.Services.AddControllers().ConfigureApiBehaviorOptions(o => {
    o.InvalidModelStateResponseFactory = c => new BadRequestObjectResult(new ApiError(
        "INVALID_REQUEST", "Dữ liệu yêu cầu không hợp lệ.", c.HttpContext.TraceIdentifier));
});
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o => {
    o.MapInboundClaims = false;
    o.IncludeErrorDetails = false;
    o.TokenValidationParameters = new TokenValidationParameters {
        ValidateIssuer = true, ValidIssuer = settings.Issuer,
        ValidateAudience = true, ValidAudience = settings.Audience,
        ValidateLifetime = true, RequireExpirationTime = true, ClockSkew = TimeSpan.Zero,
        ValidateIssuerSigningKey = true, RequireSignedTokens = true,
        IssuerSigningKey = new SymmetricSecurityKey(Convert.FromBase64String(settings.SigningKeyBase64)),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256], NameClaimType = "name", RoleClaimType = "role"
    };
    o.Events = new JwtBearerEvents {
        OnMessageReceived = c => {
            // Keep CSRF tokens anonymous and session endpoints cookie-only. No bearer token is read from cookies.
            if (c.Request.Path.StartsWithSegments("/api/auth")) c.NoResult();
            return Task.CompletedTask;
        },
        OnTokenValidated = async c => {
            var subject = c.Principal?.FindFirst("sub")?.Value;
            if (subject is null || !Guid.TryParse(c.Principal?.FindFirst("session_id")?.Value, out var id)) {
                c.Fail("Invalid session."); return;
            }
            var auth = c.HttpContext.RequestServices.GetRequiredService<AuthService>();
            var profile = await auth.ValidateAccessAsync(id, subject, c.HttpContext.RequestAborted);
            if (profile is null) { c.Fail("Session unavailable."); return; }
            // Replace potentially stale JWT roles/sites with CURRENT database authorization.
            c.Principal = TokenService.Principal(profile, id);
            c.HttpContext.Items[CurrentUser.ItemKey] = profile;
        },
        OnChallenge = async c => {
            c.HandleResponse(); c.Response.StatusCode = 401;
            c.Response.Headers.WWWAuthenticate = "Bearer";
            await c.Response.WriteAsJsonAsync(new ApiError("AUTH_REQUIRED", "Vui lòng đăng nhập lại.", c.HttpContext.TraceIdentifier));
        },
        OnForbidden = async c => {
            c.Response.StatusCode = 403;
            await c.Response.WriteAsJsonAsync(new ApiError("FORBIDDEN", "Bạn không có quyền thực hiện thao tác này.", c.HttpContext.TraceIdentifier));
        }
    };
});
builder.Services.AddAuthorization(o => {
    o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    o.AddPolicy("FinanceBusiness", p => p.RequireRole(AccessRules.Finance, AccessRules.SystemAdmin));
    o.AddPolicy("AccessManagement", p => p.RequireRole(AccessRules.SystemAdmin));
});
builder.Services.AddRateLimiter(o => {
    o.RejectionStatusCode = 429;
    o.OnRejected = async (context, ct) => {
        context.HttpContext.Response.Headers.RetryAfter = "300";
        await context.HttpContext.Response.WriteAsJsonAsync(new ApiError("RATE_LIMITED",
            "Có quá nhiều yêu cầu. Vui lòng chờ rồi thử lại.", context.HttpContext.TraceIdentifier), ct);
    };
    o.AddPolicy("login", c => RateLimitPartition.GetFixedWindowLimiter(
        c.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions {
            PermitLimit = settings.LoginRequestsPerFiveMinutesPerIp, Window = TimeSpan.FromMinutes(5), QueueLimit = 0
        }));
    o.AddPolicy("session", c => RateLimitPartition.GetFixedWindowLimiter(
        c.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

FinanceLogistics.Infrastructure.LogisticsTrade.TradeSourceRegistration.AddTradeSourceImports(builder.Services);
var app = builder.Build();
if (settings.SamlEnabled)
    app.Services.GetRequiredService<SamlProtocol>().CheckReady();
app.UseMiddleware<ApiEnvelopeMiddleware>();
if (serverUat is not null)
{
    // Exact configured scheme/host/port; no dependence on forwarded headers.
    app.Use(async (context, next) => {
        if (!serverUat.AllowsHost(context.Request.IsHttps, context.Request.Host.Host, context.Request.Host.Port))
        { context.Response.StatusCode = 403; return; }
        if (serverUat.InternalHttp && context.Request.Path.StartsWithSegments("/api"))
            context.Response.Headers.CacheControl = "no-store";
        await next(context);
    });
}
if (serverUat?.InternalHttp != true)
{
    if (!app.Environment.IsDevelopment()) app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseDefaultFiles();
app.UseStaticFiles(); // Public shell only. Financial documents must never be placed in wwwroot.
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
if (serverUat is not null)
{
    // Server UAT business writes are OFF by default, including direct API calls.
    // Auth session operations are separate; no unreviewed controller is exposed.
    app.Use(async (context, next) => {
        var action = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>();
        if (action is not null)
        {
            var controller = action.ControllerName;
            var auth = controller is "Auth" or "AuthMethods";
            // HTTP 8089 is connectivity-only unless a time-bounded business exception is approved.
            if (serverUat.InternalHttp && !serverUat.InternalHttpBusiness && (auth || !HttpMethods.IsGet(context.Request.Method) || context.User.Identity?.IsAuthenticated == true))
            { context.Response.StatusCode = 403; return; }
            var business = controller is "PoImports" or "PoPeriods" or "FinanceImports" or "NkImports" or "TradeImports" or "PoHandoff" or "PoExportHandoff" or "ReactPilot" or "Me";
            var read = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
            var submissionWrite = (controller is "PoImports" or "FinanceImports" or "NkImports" or "TradeImports")
                && action.ActionName is "Upload" or "Confirm" or "Retry";
            submissionWrite = submissionWrite || (controller == "PoExportHandoff" && action.ActionName == "Release" &&
                ExportHandoffRuntime.Allows(app.Environment, app.Configuration, context));
            if (!auth && (!business || (!read && (!submissionWrite || !HttpMethods.IsPost(context.Request.Method) ||
                !serverUat.WritesEnabled || !app.Configuration.GetValue<bool>("ReactPilot:UploadsEnabled")))))
            { context.Response.StatusCode = 403; return; }
        }
        await next(context);
    });
}
app.MapControllers();
app.MapGet("/api/health/live", () => Results.Ok(new { status = "alive" })).AllowAnonymous();
// No EnsureCreated/Migrate here: apply the reviewed SQL scripts explicitly in the target development database.
app.Run();

public partial class Program { }
