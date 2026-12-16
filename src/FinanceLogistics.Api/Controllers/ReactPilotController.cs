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
        var serverUat = environment.IsEnvironment("UAT");
        var requestAllowed = serverUat
            ? configuration.GetValue<bool>("ServerUat:Enabled") && configuration.GetValue<bool>("ServerUat:WritesEnabled") &&
              (!configuration.GetValue<bool>("ServerUat:InternalHttpEnabled") || configuration.GetValue<bool>("ServerUat:InternalHttpBusinessEnabled")) &&
              ServerUatGuard.AllowsEndpoint(configuration.GetValue<bool>("ServerUat:InternalHttpEnabled"),
                  configuration.GetValue<int>("ServerUat:InternalHttpPort", 80), Request.IsHttps,
                  Request.Host.Host, Request.Host.Port, configuration["ServerUat:HostName"] ?? "", ServerUatGuard.ValidateHttpsPort(configuration["ServerUat:HttpsPort"]))
            : environment.IsDevelopment() && Request.IsHttps && string.Equals(Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
              HttpContext.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);
        if (!requestAllowed || !user.Permissions.Contains("sources.upload") ||
            !configuration.GetValue<bool>("ReactPilot:UploadsEnabled"))
            return false;
        try
        {
            var expectedRoot = serverUat ? ServerUatGuard.StorageRoot : @"D:\FinanceLogistics_M1_Portal_Test\FileStorage";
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
            command.CommandText = $"SELECT CASE WHEN {ServerUatGuard.DatabasePredicate(true)} THEN 1 ELSE 0 END;";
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
            var xk=sourceCode is "XK_1000" or "XK_6000";
            if(xk && !ExportHandoffRuntime.Allows(environment,configuration,HttpContext,submission:true)) return Deny("EXPORT_SUBMISSION_LOCKED");
            var nk=sourceCode is "NK_1000" or "NK_6000";
            if(nk && (!configuration.GetValue<bool>("PoHandoff:DownloadEnabled") || !configuration.GetValue<bool>("NkHandoff:WritesEnabled"))) return Deny("NK_HANDOFF_LOCKED");
            await using var connection = await database.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            command.CommandText = $"""
                SELECT p.Status,p.PeriodCode,p.StartDate,p.EndDateExclusive,r.PolicySnapshotJson,
                    t.TemplateVersionId,t.Status,t.VersionNo,t.DefinitionJson,
                    (SELECT TOP(1) rel.[RowCount] FROM ingest.PoSiteRelease rel
                     WHERE rel.PeriodId=p.PeriodId AND rel.SiteCode=CASE r.SourceCode WHEN 'NK_1000' THEN N'1000' WHEN 'NK_6000' THEN N'6000' END
                     ORDER BY rel.SiteVersion DESC) AS ReleasedRows
                FROM ingest.SubmissionRequirement r
                JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
                LEFT JOIN cfg.TemplateVersion t ON t.TemplateVersionId=@template AND t.SourceCode=r.SourceCode
                WHERE {ServerUatGuard.DatabasePredicate(true)}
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
            if (row.GetInt32(7) != (xk?990002:990001)) return Deny("TEMPLATE_NOT_PILOT_VERSION");
            if (row.IsDBNull(4) || row.IsDBNull(8)) return Deny("POLICY_OR_TEMPLATE_MISSING");
            using var policy = JsonDocument.Parse(row.GetString(4));
            using var definition = JsonDocument.Parse(row.GetString(8));
            var p = policy.RootElement; var d = definition.RootElement;
            static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (Text(p, "purpose") != (environment.IsEnvironment("UAT") ? ServerUatGuard.PolicyPurpose : "PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF")) return Deny("LEGACY_POLICY");
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("businessPolicySignedOff", out var signed) || signed.ValueKind != JsonValueKind.False) return Deny("POLICY_SIGNOFF_INVALID");
            if (Text(p, "ingestionMode") != "SNAPSHOT") return Deny("INGESTION_MODE_INVALID");
            var profile = Text(d, "profile");
            if (string.IsNullOrEmpty(profile) || Text(p, "requiredProfile") != profile) return Deny("PROFILE_MISMATCH");
            var modeKey = sourceCode == "PO_UPDATED" ? "financePoPeriodMode" : scopeCode == "FINANCE_SHARED" ? "financePeriodMode" : "logisticsPeriodMode";
            if (Text(p, modeKey) != (sourceCode == "PIN_TEST_1000" ? "AS_OF_SNAPSHOT" : "SELECTED_MONTH")) return Deny("PERIOD_POLICY_INVALID");
            if(nk && (row.IsDBNull(9) || row.GetInt32(9)<=0)) return Deny("NK_HANDOFF_NOT_RELEASED");
            if(xk)
            {
                if(profile!=sourceCode+"_HEADER1_V7_CONTROLLED")return Deny("EXPORT_PROFILE_REQUIRED");
                // Separate connection: original reader remains open for the response fields.
                await using var exportConnection=await database.OpenAsync(ct);
                await using var release=exportConnection.CreateCommand();
                release.CommandText="""
                  SELECT COUNT(*) FROM ingest.SubmissionRequirement x
                  JOIN ingest.SubmissionRequirement f ON f.PeriodId=x.PeriodId AND f.SourceCode='PO_EXPORT' AND f.ScopeCode='FINANCE_SHARED'
                  JOIN ingest.PoExportSiteRelease e ON e.RequirementId=f.RequirementId AND e.BatchId=f.ActiveBatchId AND e.PeriodId=x.PeriodId AND e.SiteCode=@site AND e.[RowCount]>0
                  JOIN ingest.ImportBatch b ON b.BatchId=f.ActiveBatchId AND b.Status='COMMITTED' AND b.ErrorCount=0
                  WHERE x.RequirementId=@id;
                  """;
                release.Parameters.AddWithValue("@id",requirementId);release.Parameters.AddWithValue("@site",sourceCode[3..]);
                if(Convert.ToInt32(await release.ExecuteScalarAsync(ct))!=1)return Deny("EXPORT_NOT_RELEASED");
            }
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
