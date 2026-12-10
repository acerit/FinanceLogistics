using System.Net;
using System.Text.Json;
using FinanceLogistics.Api.Web;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Infrastructure.Imports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FinanceLogistics.Api.Controllers;

// Advisory UI readiness only. Existing API authorization still applies to every mutation.
// No database or filesystem mutation; no credentials or storage path returned.
[ApiController, Authorize]
[Route("api/react-pilot")]
public sealed class ReactPilotController(PoDatabase database, IWebHostEnvironment environment,
    IConfiguration configuration, ILogger<ReactPilotController> logger, IIdentityStore identityStore) : ControllerBase
{
    [HttpGet("submission-overview")]
    public async Task<IActionResult> SubmissionOverview([FromQuery] string period,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        var user=CurrentUser.Get(HttpContext);
        if(!user.Roles.Contains(AccessRules.SystemAdmin) || !user.Permissions.Contains("access.manage"))
            return StatusCode(403,new {code="OVERVIEW_FORBIDDEN"});
        if(!DateOnly.TryParseExact(period+"-01","yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var date) || date.Year<2000 || date.Year>2099)
            return BadRequest(new {code="INVALID_PERIOD"});
        await using var conn=await database.OpenAsync(ct);
        await using var cmd=conn.CreateCommand();
        cmd.CommandTimeout=15;
        cmd.CommandText="""
            IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
                THROW 51000,'Wrong Portal database.',1;
            WITH expected(SourceCode,ScopeCode) AS (SELECT * FROM (VALUES
              ('PO_UPDATED','FINANCE_SHARED'),('AP_REPORT','FINANCE_SHARED'),('RECEIPT_APPLICATION','FINANCE_SHARED'),
              ('SUPPLIER_PAYMENT_REGISTER','FINANCE_SHARED'),('EX_VND','FINANCE_SHARED'),('EX_USD','FINANCE_SHARED'),
              ('NK_1000','SITE_1000'),('XK_1000','SITE_1000'),('OTHER_IMPORT_1000','SITE_1000'),('OTHER_EXPORT_1000','SITE_1000'),('PIN_TEST_1000','SITE_1000'),
              ('NK_6000','SITE_6000'),('XK_6000','SITE_6000'),('OTHER_IMPORT_6000','SITE_6000'),('OTHER_EXPORT_6000','SITE_6000')) v(s,c))
            SELECT e.SourceCode,e.ScopeCode,
              CASE WHEN r.RequirementId IS NULL THEN 'NOT_CONFIGURED'
                WHEN j.Status='FAILED' THEN 'VALIDATION_FAILED'
                WHEN l.Status IN ('RECEIVED','VALIDATING') THEN 'PROCESSING'
                WHEN l.Status='INVALID' THEN 'VALIDATION_FAILED'
                WHEN l.Status='READY' AND (a.BatchId IS NULL OR l.BatchId<>a.BatchId) THEN 'AWAITING_CONFIRMATION'
                WHEN a.Status='COMMITTED' AND a.ErrorCount=0 AND a.Kind='NO_ACTIVITY' THEN 'NO_ACTIVITY'
                WHEN a.Status='COMMITTED' AND a.ErrorCount=0 AND a.Kind='DATA' THEN 'CONFIRMED'
                ELSE 'NOT_SUBMITTED' END,
              CONVERT(bit,CASE WHEN a.Status='COMMITTED' AND a.ErrorCount=0 THEN 1 ELSE 0 END)
            FROM expected e LEFT JOIN cfg.ReportingPeriod p ON p.PeriodCode=@period
            LEFT JOIN ingest.SubmissionRequirement r ON r.PeriodId=p.PeriodId AND r.SourceCode=e.SourceCode AND r.ScopeCode=e.ScopeCode
            LEFT JOIN ingest.ImportBatch a ON a.BatchId=r.ActiveBatchId AND a.RequirementId=r.RequirementId
            OUTER APPLY (SELECT TOP(1) b.BatchId,b.Status FROM ingest.ImportBatch b WHERE b.RequirementId=r.RequirementId ORDER BY b.VersionNo DESC) l
            LEFT JOIN ops.ProcessingJob j ON j.IdempotencyKey=CONCAT(CASE WHEN e.SourceCode='PO_UPDATED' THEN 'po-validate:' WHEN e.ScopeCode='FINANCE_SHARED' THEN 'finance-validate:' WHEN e.SourceCode IN ('NK_1000','NK_6000') THEN 'nk-validate:' ELSE 'trade-validate:' END,l.BatchId)
                AND j.JobType=CASE WHEN e.SourceCode='PO_UPDATED' THEN 'PO_VALIDATE' WHEN e.ScopeCode='FINANCE_SHARED' THEN 'FINANCE_VALIDATE' WHEN e.SourceCode IN ('NK_1000','NK_6000') THEN 'NK_VALIDATE' ELSE 'TRADE_VALIDATE' END
            ORDER BY e.ScopeCode,e.SourceCode;
            """;
        cmd.Parameters.AddWithValue("@period",period);
        var items=new List<object>();
        await using var row=await cmd.ExecuteReaderAsync(ct);
        while(await row.ReadAsync(ct))items.Add(new {sourceCode=row.GetString(0),scopeCode=row.GetString(1),status=row.GetString(2),hasActive=row.GetBoolean(3)});
        if(items.Count!=15)return StatusCode(409,new {code="OVERVIEW_CONTEXT_MISMATCH"});
        return Ok(new {period,items});
    }
    [HttpGet("readiness")]
    public async Task<IActionResult> Readiness(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        // One stable route for both global and requirement readiness. All-or-nothing context.
        if (Request.Query.Count == 0)
            return Ok(new { contract = "UPLOAD_V2", uploadEnabled = await RuntimeReady(ct) });
        var q = Request.Query;
        if (q.Count != 4 || q["requirementId"].Count != 1 || q["templateVersionId"].Count != 1 ||
            q["sourceCode"].Count != 1 || q["scopeCode"].Count != 1 ||
            !long.TryParse(q["requirementId"].ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var requirementId) ||
            !long.TryParse(q["templateVersionId"].ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var templateVersionId))
            return BadRequest(new { code = "INVALID_CONTEXT", message = "Invalid upload context.", correlationId = HttpContext.TraceIdentifier });
        return await RequirementReadiness(requirementId, q["sourceCode"].ToString(), q["scopeCode"].ToString(), templateVersionId, ct);
    }
    private async Task<bool> RuntimeReady(CancellationToken ct)
    {
        var user = CurrentUser.Get(HttpContext);
        if (!environment.IsDevelopment() || !Request.IsHttps ||
            !string.Equals(Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            HttpContext.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
            !user.Permissions.Contains("sources.upload") ||
            !configuration.GetValue<bool>("ReactPilot:UploadsEnabled"))
            return false;
        try
        {
            const string expectedRoot = @"D:\FinanceLogistics_M1_Portal_Test\FileStorage";
            var configuredRoot = configuration["PoImport:StorageRoot"];
            if (string.IsNullOrWhiteSpace(configuredRoot) || !Path.IsPathFullyQualified(configuredRoot) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredRoot)), expectedRoot, StringComparison.OrdinalIgnoreCase))
                return false;
            for (DirectoryInfo? dir = new(expectedRoot); dir is not null; dir = dir.Parent)
                if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            await using var connection = await database.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            command.CommandText = "SELECT CASE WHEN DB_NAME() = N'FinanceLogistics_Dev_M1_Portal_Test' AND ISNULL(CONVERT(int, SERVERPROPERTY('IsLocalDB')), 0) = 1 THEN 1 ELSE 0 END;";
            var allowed = await command.ExecuteScalarAsync(ct) is int result && result == 1;
            return allowed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "React pilot readiness check failed.");
            return false;
        }
    }
    // Diagnostic readiness is advisory; existing upload service remains authoritative.
    // Never reveal requirement existence to an actor without source upload rights.
    [HttpGet("requirements/{requirementId:long}/readiness")]
    public async Task<IActionResult> RequirementReadiness(long requirementId, [FromQuery] string sourceCode,
        [FromQuery] string scopeCode, [FromQuery] long templateVersionId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        IActionResult Deny(string reason) => Ok(new { contract = "UPLOAD_V2", uploadEnabled = false, reason, correlationId = HttpContext.TraceIdentifier });
        if (requirementId <= 0 || templateVersionId <= 0 || string.IsNullOrEmpty(sourceCode) ||
            string.IsNullOrEmpty(scopeCode) || sourceCode.Length > 40 || scopeCode.Length > 40)
            return Deny("INVALID_CONTEXT");
        if (!await RuntimeReady(ct)) return Deny("RUNTIME_LOCKED");
        try
        {
            var user = CurrentUser.Get(HttpContext);
            var source = (await identityStore.SourcesAsync(ct)).SingleOrDefault(x => x.SourceCode == sourceCode && x.ScopeCode == scopeCode);
            if (source is null || !AccessRules.CanAccessSource(user, source, "upload")) return Deny("SOURCE_FORBIDDEN");
            var nk=sourceCode is "NK_1000" or "NK_6000";
            if(nk && (!configuration.GetValue<bool>("PoHandoff:DownloadEnabled") || !configuration.GetValue<bool>("NkHandoff:WritesEnabled"))) return Deny("NK_HANDOFF_LOCKED");
            await using var connection = await database.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            command.CommandText = """
                SELECT p.Status,p.PeriodCode,p.StartDate,p.EndDateExclusive,r.PolicySnapshotJson,
                    t.TemplateVersionId,t.Status,t.VersionNo,t.DefinitionJson,
                    (SELECT TOP(1) rel.[RowCount] FROM ingest.PoSiteRelease rel
                     WHERE rel.PeriodId=p.PeriodId AND rel.SiteCode=CASE r.SourceCode WHEN 'NK_1000' THEN N'1000' WHEN 'NK_6000' THEN N'6000' END
                     ORDER BY rel.SiteVersion DESC) AS ReleasedRows
                FROM ingest.SubmissionRequirement r
                JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
                LEFT JOIN cfg.TemplateVersion t ON t.TemplateVersionId=@template AND t.SourceCode=r.SourceCode
                WHERE DB_NAME()=N'FinanceLogistics_Dev_M1_Portal_Test'
                    AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1
                    AND r.RequirementId=@requirement AND r.SourceCode=@source AND r.ScopeCode=@scope;
                """;
            command.Parameters.AddWithValue("@template", templateVersionId);
            command.Parameters.AddWithValue("@requirement", requirementId);
            command.Parameters.AddWithValue("@source", sourceCode);
            command.Parameters.AddWithValue("@scope", scopeCode);
            await using var row = await command.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct)) return Deny("REQUIREMENT_NOT_FOUND");
            if (row.GetString(0) != "OPEN") return Deny("PERIOD_NOT_OPEN");
            var start = row.GetDateTime(2);
            if (start.Day != 1 || row.GetDateTime(3) != start.AddMonths(1) || row.GetString(1) != start.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture))
                return Deny("PERIOD_RANGE_INVALID");
            if (row.IsDBNull(5)) return Deny("TEMPLATE_NOT_FOUND");
            if (row.GetString(6) != "APPROVED") return Deny("TEMPLATE_NOT_APPROVED");
            if (row.GetInt32(7) != 990001) return Deny("TEMPLATE_NOT_PILOT_VERSION");
            if (row.IsDBNull(4) || row.IsDBNull(8)) return Deny("POLICY_OR_TEMPLATE_MISSING");
            using var policy = JsonDocument.Parse(row.GetString(4));
            using var definition = JsonDocument.Parse(row.GetString(8));
            var p = policy.RootElement; var d = definition.RootElement;
            static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (Text(p, "purpose") != "PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF") return Deny("LEGACY_POLICY");
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("businessPolicySignedOff", out var signed) || signed.ValueKind != JsonValueKind.False) return Deny("POLICY_SIGNOFF_INVALID");
            if (Text(p, "ingestionMode") != "SNAPSHOT") return Deny("INGESTION_MODE_INVALID");
            var profile = Text(d, "profile");
            if (string.IsNullOrEmpty(profile) || Text(p, "requiredProfile") != profile) return Deny("PROFILE_MISMATCH");
            var modeKey = sourceCode == "PO_UPDATED" ? "financePoPeriodMode" : scopeCode == "FINANCE_SHARED" ? "financePeriodMode" : "logisticsPeriodMode";
            if (Text(p, modeKey) != (sourceCode == "PIN_TEST_1000" ? "AS_OF_SNAPSHOT" : "SELECTED_MONTH")) return Deny("PERIOD_POLICY_INVALID");
            if(nk && (row.IsDBNull(9) || row.GetInt32(9)<=0)) return Deny("NK_HANDOFF_NOT_RELEASED");
            return Ok(new { contract = "UPLOAD_V2", uploadEnabled = true, reason = "READY",
                requirementId = requirementId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                templateVersionId = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                sourceCode, scopeCode, periodCode = row.GetString(1), correlationId = HttpContext.TraceIdentifier });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "React pilot requirement readiness check failed. Correlation {CorrelationId}", HttpContext.TraceIdentifier);
            return Deny("READINESS_CHECK_FAILED");
        }
    }
}
