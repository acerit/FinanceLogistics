using FinanceLogistics.Infrastructure.LogisticsTrade;
using System.Globalization;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Application.LogisticsTrade;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace FinanceLogistics.Api.Controllers;

[ApiController]
[Authorize]
[TypeFilter(typeof(PoImportExceptionFilter))]
[Route("api/logistics/trade/{sourceCode}")]
public sealed class TradeImportsController(ITradeImportFactory factory,IIdentityStore identityStore,IConfiguration? configuration=null,IWebHostEnvironment? environment=null):ControllerBase
{
    private string SourceCode=>Convert.ToString(RouteData.Values["sourceCode"],CultureInfo.InvariantCulture)??"";
    private string ScopeCode=>TradeSourceProfiles.Get(SourceCode).ScopeCode;
    [HttpGet("/api/logistics/trade/sources")]
    public async Task<IActionResult> Sources(CancellationToken ct)
    {
        Response.Headers.CacheControl="no-store";
        var user=CurrentUser.Get(HttpContext);
        var sources=(await identityStore.SourcesAsync(ct)).Where(x=>
            TradeSourceProfiles.All.Any(p=>p.SourceCode==x.SourceCode&&p.ScopeCode==x.ScopeCode&&x.Sites.SequenceEqual(new[]{p.SiteCode}))
            &&x.OwnerRole==AccessRules.Logistics&&AccessRules.CanAccessSource(user,x));
        return Ok(sources.Select(x=>new {x.SourceCode,x.ScopeCode,x.Sites}));
    }
    private ITradeSourceImportService Imports=>factory.For(SourceCode);
    private bool IsControlledExport=>SourceCode is "XK_1000" or "XK_6000";
    private void RequireSubmissionAvailable()
    {
        // Fail closed until the 28-column parser AND release binding are implemented.
        if(IsControlledExport && !ExportSubmissionEnabled())throw new PoImportFault(409,"EXPORT_SUBMISSION_LOCKED","Use the released Finance Export workbook. Controlled Export submission is not enabled yet.");
    }
    private bool ExportSubmissionEnabled()=>environment?.IsDevelopment()==true&&configuration?.GetValue<bool>("PoExportHandoff:Enabled")==true&&configuration?.GetValue<bool>("PoExportHandoff:SubmissionEnabled")==true&&Request.IsHttps&&Request.Host.Host.Equals("localhost",StringComparison.OrdinalIgnoreCase)&&(Request.Host.Port is 7243 or 7245)&&Request.Host.Port==HttpContext.Connection.LocalPort&&HttpContext.Connection.RemoteIpAddress is { } ip&&System.Net.IPAddress.IsLoopback(ip)&&!Request.Headers.ContainsKey("Forwarded")&&!Request.Headers.ContainsKey("X-Forwarded-For")&&!Request.Headers.ContainsKey("X-Forwarded-Host")&&!Request.Headers.ContainsKey("X-Forwarded-Proto");
    [HttpGet("periods")]
    public async Task<IActionResult> Periods(CancellationToken ct)
    {await RequireAsync("read",ct);return Ok(await Imports.PeriodsAsync(ct));}
    [HttpGet("periods/{periodId:int}/requirements")]
    public async Task<IActionResult> Requirements(int periodId,CancellationToken ct)
    {await RequireAsync("read",ct);return Ok(await Imports.RequirementsAsync(periodId,ct));}
    [HttpGet("requirements/{requirementId:long}/policy")]
    public async Task<IActionResult> RequirementPolicy(long requirementId,CancellationToken ct)
    {await RequireAsync("read",ct);return Ok(await Imports.RequirementPolicyAsync(requirementId,ct));}
    [HttpGet("templates")]
    public async Task<IActionResult> Templates(CancellationToken ct)
    { await RequireAsync("read", ct); return Ok(await Imports.TemplatesAsync(ct)); }

    [HttpGet("templates/{templateVersionId:long}/file")]
    public async Task<IActionResult> BlankTemplate(long templateVersionId,CancellationToken ct)
    {
        await RequireAsync("read",ct);
        if(IsControlledExport)throw new PoImportFault(409,"EXPORT_RELEASED_WORKBOOK_REQUIRED","Download the Finance release for the selected period instead of a blank template.");
        var id=templateVersionId.ToString(CultureInfo.InvariantCulture);
        var template=(await Imports.TemplatesAsync(ct)).SingleOrDefault(t=>t.TemplateVersionId==id);
        if(template is null)
            throw new PoImportFault(404,"TRADE_TEMPLATE_NOT_FOUND","Mẫu chưa được duyệt hoặc không thuộc nguồn/site này.");
        var selected=TradeSourceProfiles.Get(SourceCode,template.Profile);
        var content=(selected.SchemaVersion is 4 or 5) || selected.IsR1Monthly || selected.IsR1Pin
            ? FinanceLogistics.Api.Assets.HeaderRowOneXlsx.Build(selected.Sheet,selected.Fields.Select(f=>(f.Column,f.Header)))
            : selected.SchemaVersion==3
            ? FinanceLogistics.Api.Assets.RealV3BlankTemplate.Build(selected)
            : selected.SchemaVersion==2 && selected.SourceCode.StartsWith("XK_",StringComparison.Ordinal)
            ? FinanceLogistics.Api.Assets.XkReal2026BlankTemplates.Read(selected.SourceCode)
            : FinanceLogistics.Api.Assets.TradeBlankTemplates.Read(SourceCode);
        if(content is null)throw new PoImportFault(404,"TRADE_TEMPLATE_NOT_FOUND","Chưa có file mẫu cho nguồn này.");
        Response.Headers.CacheControl="no-store";
        return File(content,"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",$"{SourceCode}_template_{template.VersionNo}.xlsx");
    }

    [HttpPost("requirements/{requirementId:long}/uploads")]
    [RequestSizeLimit(11 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 11 * 1024 * 1024)]
    public async Task<IActionResult> Upload(long requirementId, [FromForm] PoUploadForm form, CancellationToken ct)
    {
        var actor = await RequireAsync("upload", ct);
        RequireSubmissionAvailable();
        if (form.File is null) throw new PoImportFault(400, "FILE_REQUIRED", "Chưa chọn file.");
        // New uploads must use a newly-approved single-header-row V4 template.
        // Older V1-V3 profiles stay compiled for history, original download, and
        // frozen-batch inspection, but cannot accept a new upload through HTTP.
        var chosenId=Convert.ToString(form.TemplateVersionId,CultureInfo.InvariantCulture);
        var chosen=(await Imports.TemplatesAsync(ct)).SingleOrDefault(t=>t.TemplateVersionId==chosenId);
        if(chosen is null)throw new PoImportFault(404,"TEMPLATE_NOT_FOUND","Mẫu không được duyệt cho nguồn/site này.");
        var selected=TradeSourceProfiles.Get(SourceCode,chosen.Profile);
        if(IsControlledExport&&!selected.IsControlledExport)throw new PoImportFault(409,"EXPORT_PROFILE_REQUIRED","Download the current Finance release.");
        if(selected.HeaderRow!=1 || (selected.SchemaVersion is not (4 or 5) && !selected.IsR1Monthly && !selected.IsR1Pin))
            throw new PoImportFault(409,"HEADER_ROW_ONE_REQUIRED","File nộp mới phải dùng template được hỗ trợ: header hàng 1, dữ liệu từ hàng 2.");
        await using var stream = form.File.OpenReadStream();
        var result = await Imports.UploadAsync(new(requirementId, form.TemplateVersionId,
            form.ClientUploadId, actor, Correlation(), form.File.FileName), stream, ct);
        return Accepted($"/api/logistics/trade/{SourceCode}/batches/{result.BatchId}", result);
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
        RequireSubmissionAvailable();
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
        RequireSubmissionAvailable();
        await Imports.RetryValidationAsync(batchId, actor, Correlation(), ct);
        return Accepted($"/api/logistics/trade/{SourceCode}/batches/{batchId}", new { batchId = batchId.ToString(CultureInfo.InvariantCulture), status = "QUEUED" });
    }
    private Guid Correlation() => Guid.TryParse(HttpContext.TraceIdentifier, out var parsed) ? parsed : Guid.NewGuid();
    private async Task<long> RequireAsync(string operation, CancellationToken ct)
    {
        _ = factory.For(SourceCode);
        Response.Headers.CacheControl = "no-store";
        var source = (await identityStore.SourcesAsync(ct)).SingleOrDefault(x =>
            x.SourceCode == SourceCode && x.ScopeCode == ScopeCode);
        var user = CurrentUser.Get(HttpContext);
        if (source is null || source.OwnerRole != AccessRules.Logistics || !source.Sites.SequenceEqual(new[]{ScopeCode[5..]}) || !AccessRules.CanAccessSource(user, source, operation))
            throw new IdentityFault(403, "SOURCE_FORBIDDEN", "Bạn không có quyền thực hiện thao tác với nguồn nhập khẩu này.");
        return long.Parse(user.UserId, CultureInfo.InvariantCulture);
    }
}
