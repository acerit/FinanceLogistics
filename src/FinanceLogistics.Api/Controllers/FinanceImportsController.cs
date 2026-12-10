using System.Globalization;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Application.FinanceSources;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace FinanceLogistics.Api.Controllers;

[ApiController]
[Authorize(Policy = "FinanceBusiness")]
[TypeFilter(typeof(PoImportExceptionFilter))]
[Route("api/finance/{sourceCode}")]
public sealed class FinanceImportsController(IFinanceImportFactory factory,IIdentityStore identityStore):ControllerBase
{
    private string SourceCode=>Convert.ToString(RouteData.Values["sourceCode"],CultureInfo.InvariantCulture)??"";
    private IFinanceSourceImportService Imports=>factory.For(SourceCode);
    [HttpGet("periods")]
    public async Task<IActionResult> Periods(CancellationToken ct)
    {await RequireAsync("read",ct);return Ok(await Imports.PeriodsAsync(ct));}
    [HttpGet("periods/{periodId:int}/requirements")]
    public async Task<IActionResult> Requirements(int periodId,CancellationToken ct)
    {await RequireAsync("read",ct);return Ok(await Imports.RequirementsAsync(periodId,ct));}
    [HttpGet("templates")]
    public async Task<IActionResult> Templates(CancellationToken ct)
    { await RequireAsync("read", ct); return Ok(await Imports.TemplatesAsync(ct)); }

    [HttpGet("templates/{templateVersionId:long}/file")]
    public async Task<IActionResult> TemplateFile(long templateVersionId,CancellationToken ct,[FromQuery] string? layout=null)
    {
        await RequireAsync("read",ct);
        var t=(await Imports.TemplatesAsync(ct)).SingleOrDefault(x=>x.TemplateVersionId==templateVersionId.ToString(CultureInfo.InvariantCulture) && x.VersionNo==990001)
            ?? throw new PoImportFault(404,"TEMPLATE_NOT_FOUND","Current template not found.");
        var profile=FinanceLogistics.Infrastructure.FinanceSources.FinanceSourceProfiles.Get(SourceCode,t.Profile);
        if(layout is not (null or "compact" or "legacy") || layout is not null && SourceCode!="SUPPLIER_PAYMENT_REGISTER")
            throw new PoImportFault(400,"TEMPLATE_LAYOUT_INVALID","Choose a supported template layout.");
        var p=SourceCode=="SUPPLIER_PAYMENT_REGISTER"?FinanceLogistics.Infrastructure.FinanceSources.FinanceSourceProfiles.SupplierPasteInput(profile,layout=="legacy"):
            FinanceLogistics.Infrastructure.FinanceSources.FinanceSourceProfiles.ManualInput(profile);
        var headers=Enumerable.Range(1,p.Width).Select(c=>(c,p.Fields.SingleOrDefault(f=>f.Column==c)?.Header??""));
        return File(FinanceLogistics.Api.Assets.HeaderRowOneXlsx.Build(p.Sheet,headers),"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",SourceCode+".xlsx");
    }

    [HttpPost("requirements/{requirementId:long}/uploads")]
    [RequestSizeLimit(11 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 11 * 1024 * 1024)]
    public async Task<IActionResult> Upload(long requirementId, [FromForm] PoUploadForm form, CancellationToken ct)
    {
        var actor = await RequireAsync("upload", ct);
        if (form.File is null) throw new PoImportFault(400, "FILE_REQUIRED", "Chưa chọn file.");
        await using var stream = form.File.OpenReadStream();
        var result = await Imports.UploadAsync(new(requirementId, form.TemplateVersionId,
            form.ClientUploadId, actor, Correlation(), form.File.FileName), stream, ct);
        return Accepted($"/api/finance/{SourceCode}/batches/{result.BatchId}", result);
    }
    [HttpGet("requirements/{requirementId:long}/history")]
    public async Task<IActionResult> History(long requirementId, [FromQuery] int page = 1, CancellationToken ct = default)
    { await RequireAsync("read", ct); return Ok(await Imports.HistoryAsync(requirementId, page, ct)); }
    [HttpGet("batches/{batchId:long}")]
    public async Task<IActionResult> Batch(long batchId, CancellationToken ct)
    { await RequireAsync("read", ct); return Ok(await Imports.GetBatchAsync(batchId, ct)); }
    [HttpGet("batches/{batchId:long}/rows")]
    public async Task<IActionResult> Rows(long batchId, [FromQuery] int page = 1, CancellationToken ct = default)
    { await RequireAsync("read", ct); return Ok(await Imports.RowsAsync(batchId, page, ct)); }
    [HttpGet("batches/{batchId:long}/issues")]
    public async Task<IActionResult> Issues(long batchId, [FromQuery] int page = 1, CancellationToken ct = default, [FromQuery] string? issueCode = null)
    { await RequireAsync("read", ct); return Ok(await Imports.IssuesAsync(batchId, page, ct, issueCode)); }
    [HttpGet("batches/{batchId:long}/issues/summary")]
    public async Task<IActionResult> IssueSummary(long batchId,CancellationToken ct)
    {await RequireAsync("read",ct);return Ok(await Imports.IssueSummaryAsync(batchId,ct));}
    [HttpGet("batches/{batchId:long}/review-workbook")]
    public async Task<IActionResult> ReviewWorkbook(long batchId,CancellationToken ct)
    {
        await RequireAsync("read",ct);
        var bytes=await FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.CreateAsync(
            ()=>Imports.GetBatchAsync(batchId,ct),()=>Imports.OpenOriginalAsync(batchId,ct),
            page=>Imports.IssuesAsync(batchId,page,ct),page=>Imports.RowsAsync(batchId,page,ct),
            row=>new FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.ReviewRow(row.RecordNumber,row.SheetName,row.RawCells),false,ct);
        Response.Headers.CacheControl="private, no-store";
        Response.Headers["X-Content-Type-Options"]="nosniff";
        return File(bytes,"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",$"review_{batchId}.xlsx");
    }
    [HttpGet("batches/{batchId:long}/original")]
    public async Task<IActionResult> Original(long batchId, CancellationToken ct)
    {
        await RequireAsync("read", ct);
        var file = await Imports.OpenOriginalAsync(batchId, ct);
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Content, "application/octet-stream", file.OriginalName, enableRangeProcessing: false);
    }
    [HttpPost("batches/{batchId:long}/confirm")]
    public async Task<IActionResult> Confirm(long batchId, [FromBody] PoConfirmBody body, CancellationToken ct)
    {
        var actor = await RequireAsync("confirm", ct);
        byte[] expected;
        try { expected = Convert.FromBase64String(body.ExpectedRequirementRowVersion ?? ""); }
        catch (FormatException) { throw new PoImportFault(400, "ROWVERSION_REQUIRED", "Mã phiên bản preview không hợp lệ."); }
        if (expected.Length != 8) throw new PoImportFault(400, "ROWVERSION_REQUIRED", "Cần mã phiên bản lấy từ preview.");
        var result = await Imports.ConfirmAtomicallyAsync(new(batchId, actor, expected, body.AcceptWarnings, Correlation()), ct);
        return Ok(new { batchId = result.BatchId.ToString(CultureInfo.InvariantCulture),
            requirementId = result.RequirementId.ToString(CultureInfo.InvariantCulture), result.AlreadyCurrent });
    }
    [HttpPost("batches/{batchId:long}/retry-validation")]
    public async Task<IActionResult> Retry(long batchId, CancellationToken ct)
    {
        var actor = await RequireAsync("upload", ct);
        await Imports.RetryValidationAsync(batchId, actor, Correlation(), ct);
        return Accepted($"/api/finance/{SourceCode}/batches/{batchId}", new { batchId = batchId.ToString(CultureInfo.InvariantCulture), status = "QUEUED" });
    }
    private Guid Correlation() => Guid.TryParse(HttpContext.TraceIdentifier, out var parsed) ? parsed : Guid.NewGuid();
    private async Task<long> RequireAsync(string operation, CancellationToken ct)
    {
        _ = factory.For(SourceCode);
        Response.Headers.CacheControl = "no-store";
        var source = (await identityStore.SourcesAsync(ct)).SingleOrDefault(x =>
            x.SourceCode == SourceCode && x.ScopeCode == "FINANCE_SHARED");
        var user = CurrentUser.Get(HttpContext);
        if (source is null || !AccessRules.CanAccessSource(user, source, operation))
            throw new IdentityFault(403, "SOURCE_FORBIDDEN", "Bạn không có quyền thực hiện thao tác với nguồn Finance này.");
        return long.Parse(user.UserId, CultureInfo.InvariantCulture);
    }
}
