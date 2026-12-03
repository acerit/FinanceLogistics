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
    private const bool ReleaseBindingImplemented = false;
    [HttpGet]
    public Task<FileContentResult> Download(string sourceCode, int periodId, CancellationToken ct) =>
        PoHandoffDownload.ExecuteAsync(HttpContext, identityStore, sourceCode, periodId,
            configuration.GetValue<bool>("PoHandoff:DownloadEnabled") && ReleaseBindingImplemented, // fail closed until release-bound download exists.
            new SqlPoHandoffReader(database).ReadAsync, logger, ct);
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
            (!user.Roles.Contains(AccessRules.Finance) && !user.Sites.SequenceEqual(new[]{site})))
            throw new IdentityFault(403,"SOURCE_FORBIDDEN","You do not have access to this source.");
        if (!enabled)
            throw new PoImportFault(409,"HANDOFF_DISABLED","PO handoff download is not available yet.");
        if (periodId <= 0)
            throw new PoImportFault(404,"HANDOFF_PERIOD_NOT_FOUND","Reporting period not found.");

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

    private static PoImportFault Unavailable() => new(409,"HANDOFF_PO_UNAVAILABLE",
        "PO handoff is not available. Contact Finance or IT.");
}
