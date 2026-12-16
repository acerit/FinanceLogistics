using System.Globalization;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace FinanceLogistics.Api.Controllers;

[ApiController]
[Authorize(Policy = "FinanceBusiness")]
[TypeFilter(typeof(PoImportExceptionFilter))]
[Route("api/po")]
public sealed class PoImportsController(IPoImportService imports, SqlPoControlledRelease release, PoTrustedReviewToken tokens,
    IIdentityStore identityStore, IConfiguration configuration, TimeProvider clock) : ControllerBase
{
    [HttpGet("templates")]
    public async Task<IActionResult> Templates(CancellationToken ct)
    { await RequireAsync("read", ct); return Ok(await imports.TemplatesAsync(ct)); }

    [HttpGet("templates/{templateVersionId:long}/file")]
    public async Task<IActionResult> TemplateFile(long templateVersionId,CancellationToken ct)
    {
        await RequireAsync("read",ct);
        var t=(await imports.TemplatesAsync(ct)).SingleOrDefault(x=>x.TemplateVersionId==templateVersionId.ToString(CultureInfo.InvariantCulture) && x.VersionNo==990001 && x.Profile==FinanceLogistics.Infrastructure.Imports.PoProfile.FinanceProductLineCode)
            ?? throw new PoImportFault(404,"TEMPLATE_NOT_FOUND","Current PO template not found.");
        return File(FinanceLogistics.Api.Assets.HeaderRowOneXlsx.Build("PO update",FinanceLogistics.Infrastructure.Imports.PoProfile.HeadersFor(t.Profile).Select((h,i)=>(i+1,h))),"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet","PO_IMPORT.xlsx");
    }
    [HttpPost("requirements/{requirementId:long}/uploads")]
    [RequestSizeLimit(11 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 11 * 1024 * 1024)]
    public async Task<IActionResult> Upload(long requirementId, [FromForm] PoUploadForm form, CancellationToken ct)
    {
        var actor = await RequireAsync("upload", ct);
        if (form.File is null) throw new PoImportFault(400, "FILE_REQUIRED", "Chưa chọn file.");
        await using var stream = form.File.OpenReadStream();
        var result = await imports.UploadAsync(new(requirementId, form.TemplateVersionId,
            form.ClientUploadId, actor, Correlation(), form.File.FileName), stream, ct);
        return Accepted($"/api/po/batches/{result.BatchId}", result);
    }
    [HttpGet("requirements/{requirementId:long}/history")]
    public async Task<IActionResult> History(long requirementId, [FromQuery] int page = 1, CancellationToken ct = default)
    { await RequireAsync("read", ct); return Ok(await imports.HistoryAsync(requirementId, page, ct)); }
    [HttpGet("batches/{batchId:long}")]
    public async Task<IActionResult> Batch(long batchId, CancellationToken ct)
    { await RequireAsync("read", ct); return Ok(await imports.GetBatchAsync(batchId, ct)); }
    [HttpGet("batches/{batchId:long}/rows")]
    public async Task<IActionResult> Rows(long batchId, [FromQuery] int page = 1, CancellationToken ct = default)
    { await RequireAsync("read", ct); return Ok(await imports.RowsAsync(batchId, page, ct)); }
    [HttpGet("batches/{batchId:long}/issues")]
    public async Task<IActionResult> Issues(long batchId, [FromQuery] int page = 1, CancellationToken ct = default)
    { await RequireAsync("read", ct); return Ok(await imports.IssuesAsync(batchId, page, ct)); }
    [HttpGet("batches/{batchId:long}/review-workbook")]
    public async Task<IActionResult> ReviewWorkbook(long batchId,CancellationToken ct)
    {
        await RequireAsync("read",ct);
        var bytes=await FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.CreateAsync(
            ()=>imports.GetBatchAsync(batchId,ct),()=>imports.OpenOriginalAsync(batchId,ct),
            page=>imports.IssuesAsync(batchId,page,ct),page=>imports.RowsAsync(batchId,page,ct),
            row=>new FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.ReviewRow(row.RecordNumber,row.SheetName,row.RawCells),true,ct);
        Response.Headers.CacheControl="private, no-store";
        Response.Headers["X-Content-Type-Options"]="nosniff";
        return File(bytes,"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",$"review_{batchId}.xlsx");
    }
    [HttpGet("batches/{batchId:long}/original")]
    public async Task<IActionResult> Original(long batchId, CancellationToken ct)
    {
        await RequireAsync("read", ct);
        var file = await imports.OpenOriginalAsync(batchId, ct);
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Content, "application/octet-stream", file.OriginalName, enableRangeProcessing: false);
    }
    [HttpGet("batches/{batchId:long}/release-review")]
    public async Task<IActionResult> ReleaseReview(long batchId, CancellationToken ct)
    {
        var actor=await RequireAsync("confirm",ct);
        RequireEnabled();
        var session=Session();
        var snapshot=await release.PreviewAsync(batchId,actor,ct);
        var issued=tokens.Issue(actor,session,batchId,SqlPoControlledRelease.Digest(snapshot));
        var r=snapshot.Review;
        object Site(PoSiteReleaseImpact x)=>new {x.SiteCode, currentReleaseId=x.CurrentReleaseId?.ToString(CultureInfo.InvariantCulture),
            x.CurrentRows,x.ProposedRows,x.MatchedRows,x.RemovedRows,x.AddedRows,x.RequiresRelease,
            currentVersion=snapshot.Versions.Single(v=>v.SiteCode==x.SiteCode).CurrentVersion,
            proposedVersion=snapshot.Versions.Single(v=>v.SiteCode==x.SiteCode).ProposedVersion};
        return Ok(new {batchId=batchId.ToString(CultureInfo.InvariantCulture), requirementId=r.RequirementId.ToString(CultureInfo.InvariantCulture),
            period=r.Start.ToString("yyyy-MM",CultureInfo.InvariantCulture), r.FirstRelease,r.RequiresReason,r.LegacyBootstrap,r.WarningCount,
            impact=new[]{Site(r.Site1000),Site(r.Site6000)}, controls=snapshot.Sites, warnings=snapshot.Warnings,
            method=snapshot.Method, diagnosticOnly=true, reviewToken=issued.Token,expiresAtUtc=issued.Ticket.ExpiresAtUtc});
    }
    [HttpPost("batches/{batchId:long}/confirm")]
    public async Task<IActionResult> Confirm(long batchId, [FromBody] PoReleaseConfirmBody body, CancellationToken ct)
    {
        var actor=await RequireAsync("confirm",ct);
        RequireEnabled();
        var ticket=tokens.Read(body.ReviewToken,actor,Session(),batchId);
        var result=await release.ConfirmAsync(batchId,actor,ticket.Digest,ticket.ExpiresAtUtc,clock,
            new(body.PeriodAndCompleteness,body.ControlTotals,body.WarningsAndRelease,body.RevisionReason),body.AcceptWarnings,Correlation(),ct);
        return Ok(result);
    }
    private Guid Session()=>Guid.TryParse(User.FindFirst("session_id")?.Value,out var session)&&session!=Guid.Empty?session:
        throw new IdentityFault(401,"SESSION_EXPIRED","Sign in again before reviewing a release.");
    private void RequireEnabled()
    {
        if(!configuration.GetValue<bool>("PoRelease:Enabled"))
            throw new PoImportFault(409,"PO_RELEASE_DISABLED","Controlled Finance release is disabled.");
    }
    [HttpPost("batches/{batchId:long}/retry-validation")]
    public async Task<IActionResult> Retry(long batchId, CancellationToken ct)
    {
        var actor = await RequireAsync("upload", ct);
        await imports.RetryValidationAsync(batchId, actor, Correlation(), ct);
        return Accepted($"/api/po/batches/{batchId}", new { batchId = batchId.ToString(CultureInfo.InvariantCulture), status = "QUEUED" });
    }
    private Guid Correlation() => Guid.TryParse(HttpContext.TraceIdentifier, out var parsed) ? parsed : Guid.NewGuid();
    private async Task<long> RequireAsync(string operation, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var user = CurrentUser.Get(HttpContext);
        var source = (await identityStore.SourcesAsync(ct)).SingleOrDefault(x =>
            x.SourceCode == "PO_UPDATED" && x.ScopeCode == "FINANCE_SHARED");
        if (source is null || source.OwnerRole != AccessRules.Finance || !AccessRules.HasBusinessWideAccess(user) || !AccessRules.CanAccessSource(user, source, operation))
            throw new IdentityFault(403, "SOURCE_FORBIDDEN", "Bạn không có quyền thực hiện thao tác với PO_IMPORT.");
        return long.Parse(user.UserId, CultureInfo.InvariantCulture);
    }
}

public sealed class PoUploadForm
{
    public IFormFile? File { get; set; }
    public long TemplateVersionId { get; set; }
    public Guid ClientUploadId { get; set; }
}
// Shared legacy contract for non-PO import controllers; not accepted by controlled PO confirm.
public sealed record PoConfirmBody(string? ExpectedRequirementRowVersion, bool AcceptWarnings);
public sealed record PoReleaseConfirmBody(string? ReviewToken, bool PeriodAndCompleteness, bool ControlTotals,
    bool WarningsAndRelease, bool AcceptWarnings, string? RevisionReason);

public sealed class PoImportExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not PoImportFault fault) return;
        context.Result = new ObjectResult(new { code = fault.Code, message = fault.Message,
            correlationId = context.HttpContext.TraceIdentifier }) { StatusCode = fault.Status };
        context.ExceptionHandled = true;
    }
}
