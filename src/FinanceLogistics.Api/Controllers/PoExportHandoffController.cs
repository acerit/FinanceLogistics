using System.Globalization;
using System.Net;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.FinanceSources;
using FinanceLogistics.Infrastructure.Imports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FinanceLogistics.Api.Controllers;

public sealed record ExportReleaseRequest(string? ExpectedBatchId,string? Reason);

[ApiController]
[Authorize]
[TypeFilter(typeof(PoImportExceptionFilter))]
public sealed class PoExportHandoffController(IIdentityStore identities,PoDatabase database,IConfiguration configuration,IWebHostEnvironment environment):ControllerBase
{
    private SqlPoExportHandoff Service=>new(database);
    private bool Enabled=>environment.IsDevelopment()&&configuration.GetValue<bool>("PoExportHandoff:Enabled")&&Request.IsHttps&&
        string.Equals(Request.Host.Host,"localhost",StringComparison.OrdinalIgnoreCase)&&HttpContext.Connection.RemoteIpAddress is IPAddress ip&&IPAddress.IsLoopback(ip)&&
        (Request.Host.Port is 7243 or 7245) && Request.Host.Port==HttpContext.Connection.LocalPort&&
        !Request.Headers.ContainsKey("X-Forwarded-For")&&!Request.Headers.ContainsKey("X-Forwarded-Host")&&!Request.Headers.ContainsKey("X-Forwarded-Proto")&&!Request.Headers.ContainsKey("Forwarded");
    private void Headers(){Response.Headers.CacheControl="private, no-store";Response.Headers["X-Content-Type-Options"]="nosniff";}
    private void RequireEnabled(){if(!Enabled)throw new PoImportFault(409,"EXPORT_HANDOFF_DISABLED","Export handoff is enabled only for approved local DEV testing.");}
    private async Task<long> RequireFinanceAsync(string operation,CancellationToken ct)
    {
        Headers();var user=CurrentUser.Get(HttpContext);
        var source=(await identities.SourcesAsync(ct)).SingleOrDefault(x=>x.SourceCode=="PO_EXPORT"&&x.ScopeCode=="FINANCE_SHARED");
        if(source is null||source.OwnerRole!=AccessRules.Finance||!AccessRules.HasBusinessWideAccess(user)||!AccessRules.CanAccessSource(user,source,operation))
            throw new IdentityFault(403,"SOURCE_FORBIDDEN","You do not have access to Finance Export.");
        return long.Parse(user.UserId,CultureInfo.InvariantCulture);
    }
    private async Task<string> RequireSiteAsync(string sourceCode,CancellationToken ct)
    {
        Headers();var user=CurrentUser.Get(HttpContext);
        var site=sourceCode switch{"XK_1000"=>"1000","XK_6000"=>"6000",_=>throw new PoImportFault(404,"EXPORT_SOURCE_NOT_FOUND","Export source not found.")};
        var source=(await identities.SourcesAsync(ct)).SingleOrDefault(x=>x.SourceCode==sourceCode&&x.ScopeCode=="SITE_"+site);
        if(source is null||source.OwnerRole!=AccessRules.Logistics||!source.Sites.SequenceEqual(new[]{site})||!AccessRules.CanAccessSource(user,source)||
            (!AccessRules.HasBusinessWideAccess(user)&&!user.Sites.SequenceEqual(new[]{site})))
            throw new IdentityFault(403,"SOURCE_FORBIDDEN","You do not have access to this source.");
        return site;
    }
    [HttpGet("api/finance/PO_EXPORT/periods/{periodId:int}/export-release")]
    public async Task<IActionResult> FinanceStatus(int periodId,CancellationToken ct)
    {
        var actor=await RequireFinanceAsync("read",ct);
        return Ok(Enabled?await Service.FinanceStatusAsync(periodId,actor,ct):new ExportReleaseStatus("DISABLED",null,false,null,null));
    }
    [HttpPost("api/finance/PO_EXPORT/periods/{periodId:int}/export-release")]
    public async Task<IActionResult> Release(int periodId,[FromBody] ExportReleaseRequest body,CancellationToken ct)
    {
        var actor=await RequireFinanceAsync("confirm",ct);RequireEnabled();
        if(!long.TryParse(body.ExpectedBatchId,NumberStyles.None,CultureInfo.InvariantCulture,out var batch)||batch<=0)
            throw new PoImportFault(400,"EXPORT_EXPECTED_BATCH_REQUIRED","Refresh the current Finance batch before releasing.");
        return Ok(await Service.ReleaseAsync(periodId,batch,actor,body.Reason,Guid.TryParse(HttpContext.TraceIdentifier,out var id)?id:Guid.NewGuid(),ct));
    }
    [HttpGet("api/logistics/trade/{sourceCode}/periods/{periodId:int}/export-handoff/status")]
    public async Task<IActionResult> SiteStatus(string sourceCode,int periodId,CancellationToken ct)
    {
        var site=await RequireSiteAsync(sourceCode,ct);
        return Ok(Enabled?await Service.SiteStatusAsync(site,periodId,ct):new ExportSiteStatus("DISABLED"));
    }
    [HttpGet("api/logistics/trade/{sourceCode}/periods/{periodId:int}/export-handoff")]
    public async Task<IActionResult> Download(string sourceCode,int periodId,CancellationToken ct)
    {
        var site=await RequireSiteAsync(sourceCode,ct);RequireEnabled();
        var file=await Service.DownloadAsync(site,periodId,ct);
        return File(file.Content,PoHandoffDownload.Xlsx,file.FileName,enableRangeProcessing:false);
    }
}
