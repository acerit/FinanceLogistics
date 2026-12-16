using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FinanceLogistics.Api.Controllers;

[ApiController]
[Authorize]
[TypeFilter(typeof(PoImportExceptionFilter))]
[Route("api/logistics/nk/{sourceCode}/periods/{periodId:int}/po-handoff")]
public sealed class PoHandoffController(IIdentityStore identityStore, PoDatabase database,
    IConfiguration configuration, ILogger<PoHandoffController> logger) : ControllerBase
{
    // Advisory status only; never serialize Finance rows or other-site releases.
    [HttpGet("status")]
    public async Task<IActionResult> Status(string sourceCode, int periodId, CancellationToken ct)
    {
        var (site, _) = await PoHandoffDownload.AuthorizeAsync(HttpContext, identityStore, sourceCode, periodId,
            configuration.GetValue<bool>("PoHandoff:DownloadEnabled"), ct);
        await using var c = await database.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandTimeout = 10;
        cmd.CommandText = $"""
            IF NOT {ServerUatGuard.DatabasePredicate(true)}
                THROW 51000,'Portal TEST required',1;
            SELECT CASE WHEN r.RequirementId IS NULL THEN 'NOT_RELEASED'
                        WHEN rel.ReleaseId IS NULL THEN 'NOT_RELEASED'
                        WHEN b.BatchId IS NULL OR b.Status<>'COMMITTED' OR b.ErrorCount<>0 OR v.ReviewId IS NULL OR v.CandidateBatchId<>b.BatchId THEN 'UNAVAILABLE'
                        WHEN rel.[RowCount]=0 THEN 'NO_SITE_ROWS'
                        ELSE 'RELEASED' END AS ReleaseState, rel.[RowCount]
            FROM cfg.ReportingPeriod p
            LEFT JOIN ingest.SubmissionRequirement r ON r.PeriodId=p.PeriodId AND r.SourceCode='PO_UPDATED' AND r.ScopeCode='FINANCE_SHARED'
            LEFT JOIN ingest.ImportBatch b ON b.BatchId=r.ActiveBatchId AND b.RequirementId=r.RequirementId
            OUTER APPLY (SELECT TOP(1) ReviewId,CandidateBatchId FROM ingest.PoReleaseReview WHERE PeriodId=p.PeriodId AND RequirementId=r.RequirementId ORDER BY ReviewId DESC) v
            OUTER APPLY (SELECT TOP(1) s.ReleaseId,s.[RowCount] FROM ingest.PoSiteRelease s JOIN ingest.PoReleaseReview q ON q.ReviewId=s.ReviewId AND q.RequirementId=r.RequirementId WHERE s.PeriodId=p.PeriodId AND s.SiteCode=@site ORDER BY s.SiteVersion DESC) rel
            WHERE p.PeriodId=@period;
            """;
        cmd.Parameters.AddWithValue("@site", site);
        cmd.Parameters.AddWithValue("@period", periodId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var state = "UNAVAILABLE";
        int? rowCount = null;
        if (await reader.ReadAsync(ct))
        {
            state = reader.GetString(0);
            if ((state is "RELEASED" or "NO_SITE_ROWS") && !reader.IsDBNull(1))
                rowCount = reader.GetInt32(1);
        }
        return Ok(new { state, rowCount, periodId = periodId.ToString(System.Globalization.CultureInfo.InvariantCulture), sourceCode });
    }

    [HttpGet]
    public Task<FileContentResult> Download(string sourceCode, int periodId, CancellationToken ct) =>
        PoHandoffDownload.ExecuteReleasedAsync(HttpContext, identityStore, sourceCode, periodId,
            configuration.GetValue<bool>("PoHandoff:DownloadEnabled"),
            new SqlPoReleasedDownload(database).ReadAsync,
            identity => new PoWorkbookReleaseToken(HttpContext.RequestServices.GetRequiredService<IDataProtectionProvider>()).Issue(identity), logger, ct);
}

// Same execution path used by the controller and in-process checks. The delegate is supplied
// exclusively by server code, never by request data. Full snapshots must never be serialized.
public static class PoHandoffDownload
{
    public const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public static async Task<FileContentResult> ExecuteAsync(HttpContext http, IIdentityStore identityStore,
        string sourceCode, int periodId, bool enabled,
        Func<int,CancellationToken,Task<PoHandoffReadSnapshot>> read, ILogger logger, CancellationToken ct)
    {
        var (site, sourceValue) = await AuthorizeAsync(http,identityStore,sourceCode,periodId,enabled,ct);
        var user = CurrentUser.Get(http);

        PoHandoffReadSnapshot snapshot;
        try { snapshot = await read(periodId,ct); }
        catch (PoImportFault e) when (e.Status is 404 or 409)
        {
            // Never expose whole-batch diagnostic details to either Logistics site.
            logger.LogWarning("PO handoff unavailable: user {UserId}, site {Site}, period {PeriodId}, code {Code}.",
                user.UserId,site,periodId,e.Code);
            throw e.Status == 404
                ? new PoImportFault(404,"HANDOFF_PERIOD_NOT_FOUND","Reporting period not found.")
                : Unavailable();
        }
        if (snapshot.PeriodId != periodId || snapshot.SourceBatchId <= 0 || snapshot.RequirementId <= 0)
            throw Unavailable();
        // The Reader validates the full batch; only the authorized partition reaches the generator.
        var rows = snapshot.Rows.Where(r=>string.Equals(r.SourceCodeText,sourceValue,StringComparison.OrdinalIgnoreCase)).ToArray();
        if (rows.Length == 0)
            throw new PoImportFault(409,"HANDOFF_NO_SITE_ROWS","No PO handoff data for this site in the selected period.");
        PoHandoffFile file;
        try
        {
            var result = PoHandoffGenerator.Generate(snapshot.PeriodId,snapshot.SourceBatchId,snapshot.Start,rows,ct);
            file = result.Sites.Single(f=>f.SiteCode==site);
            if (file.Content is null || file.RowCount != rows.Length || result.Sites.Any(f=>f.SiteCode!=site && (f.Content is not null || f.RowCount!=0)))
                throw new InvalidDataException("Unexpected handoff partition.");
        }
        catch (InvalidDataException)
        {
            logger.LogWarning("PO handoff generation rejected: user {UserId}, site {Site}, period {PeriodId}, batch {BatchId}.",
                user.UserId,site,periodId,snapshot.SourceBatchId);
            throw Unavailable();
        }
        // Internal diagnostic trace only, not a durable audit or C4 version token.
        logger.LogInformation("PO handoff generated: user {UserId}, site {Site}, period {PeriodId}, batch {BatchId}.",
            user.UserId,site,periodId,snapshot.SourceBatchId);
        return new FileContentResult(file.Content!,Xlsx){FileDownloadName=file.FileName,EnableRangeProcessing=false};
    }

    // Legacy ExecuteAsync is retained only for historical in-process regression tests.
    // The route uses only this release-bound path.
    public static async Task<FileContentResult> ExecuteReleasedAsync(HttpContext http,IIdentityStore identityStore,
        string sourceCode,int periodId,bool enabled,Func<string,int,CancellationToken,Task<PoReleasedWorkbook>> read,
        Func<PoReleaseIdentity,string> issue,ILogger logger,CancellationToken ct)
    {
        var (site, _) = await AuthorizeAsync(http,identityStore,sourceCode,periodId,enabled,ct);
        try
        {
            var result=await read(site,periodId,ct);
            var id=result.Identity;var file=result.File;
            if(id.SiteCode!=site||id.PeriodId!=periodId||id.ReleaseId<=0||id.Version<=0||file.SiteCode!=site||file.Profile!=id.Profile||
                file.Content is null||file.RowCount!=id.RowCount||file.RowCount<=0)throw new InvalidDataException("Release context differs.");
            var bytes=PoReleaseWorkbookMetadata.Attach(file.Content,issue(id));
            logger.LogInformation("PO release workbook prepared: user {UserId}, site {Site}, period {PeriodId}, release {ReleaseId}.",CurrentUser.Get(http).UserId,site,periodId,id.ReleaseId);
            return new FileContentResult(bytes,Xlsx){FileDownloadName=file.FileName,EnableRangeProcessing=false};
        }
        catch(PoImportFault e)when(e.Status is 404 or 409)
        {
            logger.LogWarning("PO release download blocked: site {Site}, period {Period}, code {Code}.",site,periodId,e.Code);
            if(e.Code=="HANDOFF_NO_SITE_ROWS")throw new PoImportFault(409,e.Code,"No PO handoff data for this site in the selected period.");
            if(e.Status==404)throw new PoImportFault(404,"HANDOFF_PERIOD_NOT_FOUND","Reporting period not found.");
            throw Unavailable();
        }
        catch(InvalidDataException){throw Unavailable();}
    }
    internal static async Task<(string Site,string SourceValue)> AuthorizeAsync(HttpContext http,IIdentityStore identityStore,
        string sourceCode,int periodId,bool enabled,CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var user = CurrentUser.Get(http);
        var (site, sourceValue) = sourceCode switch
        {
            "NK_1000" => ("1000", "AGBS"),
            "NK_6000" => ("6000", "CSS"),
            _ => throw new PoImportFault(404, "HANDOFF_SOURCE_NOT_FOUND", "PO handoff source not found.")
        };
        var source = (await identityStore.SourcesAsync(ct)).SingleOrDefault(s =>
            s.SourceCode == sourceCode && s.ScopeCode == "SITE_" + site);
        // Finance retains its approved cross-site business role. Logistics-only accounts
        // must have exactly one site; fail closed on accidental dual-site assignment.
        if (source is null || source.OwnerRole != AccessRules.Logistics ||
            !source.Sites.SequenceEqual(new[]{site}) || !AccessRules.CanAccessSource(user,source) ||
            (!AccessRules.HasBusinessWideAccess(user) && !user.Sites.SequenceEqual(new[]{site})))
            throw new IdentityFault(403,"SOURCE_FORBIDDEN","You do not have access to this source.");
        if (!enabled)
            throw new PoImportFault(409,"HANDOFF_DISABLED","PO handoff download is not available yet.");
        if (periodId <= 0)
            throw new PoImportFault(404,"HANDOFF_PERIOD_NOT_FOUND","Reporting period not found.");

        return (site,sourceValue);
    }

    private static PoImportFault Unavailable() => new(409,"HANDOFF_PO_UNAVAILABLE",
        "PO handoff is not available. Contact Finance or IT.");
}
