using System.Reflection;
using System.IO.Compression;
using System.Xml.Linq;
using FinanceLogistics.Api.Contracts;
using FinanceLogistics.Api.Controllers;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using FinanceLogistics.Infrastructure.Imports;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

var count=0; var reads=0; var sourceReads=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);count++;}
SourceAccess Source(string site)=>new("NK_"+site,"SITE_"+site,AccessRules.Logistics,[site],true);
SourceAccess[] sources=[Source("1000"),Source("6000")];
var store=Proxy.Make<IIdentityStore>((m,a)=>{if(m.Name!="SourcesAsync")throw new NotSupportedException(m.Name);sourceReads++;return Task.FromResult(sources);});
UserProfile User(string role,string[] sites,string[]? permissions=null)=>new("1","synthetic",null,"Synthetic",[role],sites,permissions??["sources.read"]);
var l1=User(AccessRules.Logistics,["1000"]);var l6=User(AccessRules.Logistics,["6000"]);var finance=User(AccessRules.Finance,["1000","6000"]);var admin=User(AccessRules.SystemAdmin,["1000","6000"]);
PoUpdateLine Row(string source,string receipt)=>new(){BatchId=71,SourceCodeText=source,TransactionDate=new(2026,1,5),ReceiptNumber=receipt,PoNumber="000001",PoLineReference="01",PoCurrency="USD",ReceiptQuantity=1,PoUnitPrice=12.34m,InvoiceNumber="INV-001",ProductLine="0007"};
var a=Row("AGBS","AGBS-PRIVATE-001");var b=Row("CSS","CSS-PRIVATE-001");
var data=new PoHandoffReadSnapshot(13,17,71,new(2026,1,1),[a,b,a]);
Func<int,CancellationToken,Task<PoHandoffReadSnapshot>> backend=(id,ct)=>Task.FromResult(data);
Task<PoHandoffReadSnapshot> Read(int id,CancellationToken ct){reads++;return backend(id,ct);}
DefaultHttpContext Context(UserProfile? user){var h=new DefaultHttpContext();if(user is not null)h.Items[CurrentUser.ItemKey]=user;return h;}
Task<FileContentResult> Download(DefaultHttpContext h,string site="1000",int period=13,bool enabled=true)=>PoHandoffDownload.ExecuteAsync(h,store,"NK_"+site,period,enabled,Read,NullLogger.Instance,default);
async Task Deny(UserProfile? user,string site,int status,string code,string name,bool enabled=true,int period=13,bool expectRead=false)
{
 var before=reads;var h=Context(user);
 try{await Download(h,site,period,enabled);Check(false,name);}
 catch(IdentityFault e){Check(e.Status==status&&e.Code==code&&reads-before==(expectRead?1:0)&&h.Response.Headers.CacheControl.ToString().Contains("no-store"),name);}
 catch(PoImportFault e){Check(e.Status==status&&e.Code==code&&reads-before==(expectRead?1:0)&&h.Response.Headers.CacheControl.ToString().Contains("no-store"),name);}
}
Check(typeof(PoHandoffController).GetCustomAttribute<AuthorizeAttribute>() is not null&&typeof(PoHandoffController).GetCustomAttribute<AllowAnonymousAttribute>() is null,"controller requires authenticated request");
Check(typeof(PoHandoffController).GetCustomAttribute<RouteAttribute>()?.Template=="api/logistics/nk/{sourceCode}/periods/{periodId:int}/po-handoff"&&typeof(PoHandoffController).GetMethod("Download")!.GetCustomAttribute<HttpGetAttribute>() is not null,"GET route matches NK site scope");
await Deny(null,"1000",401,"SESSION_EXPIRED","missing current identity blocked");
Check(sourceReads==0,"anonymous request never reads source catalog");
await Deny(l1,"6000",403,"SOURCE_FORBIDDEN","1000 cannot request 6000 before SQL");
await Deny(l6,"1000",403,"SOURCE_FORBIDDEN","6000 cannot request 1000 before SQL");
await Deny(User(AccessRules.Logistics,[]),"1000",403,"SOURCE_FORBIDDEN","no assigned site blocked");
await Deny(User(AccessRules.Logistics,["1000","6000"]),"1000",403,"SOURCE_FORBIDDEN","dual-site logistics-only blocked");
await Deny(User(AccessRules.SystemAdmin,["1000"],[]),"1000",403,"SOURCE_FORBIDDEN","admin missing read permission blocked");
await Deny(User(AccessRules.Logistics,["1000"],[]),"1000",403,"SOURCE_FORBIDDEN","missing read permission blocked");
await Deny(l1,"9999",404,"HANDOFF_SOURCE_NOT_FOUND","unknown source blocked");
sources=[Source("1000") with {IsActive=false},Source("6000")];await Deny(l1,"1000",403,"SOURCE_FORBIDDEN","inactive source blocked");
sources=[Source("1000") with {OwnerRole=AccessRules.Finance},Source("6000")];await Deny(finance,"1000",403,"SOURCE_FORBIDDEN","wrong catalog owner blocked");
sources=[Source("1000") with {Sites=["6000"]},Source("6000")];await Deny(finance,"1000",403,"SOURCE_FORBIDDEN","wrong catalog site blocked");
sources=[Source("1000") with {ScopeCode="SITE_6000"},Source("6000")];await Deny(l1,"1000",403,"SOURCE_FORBIDDEN","wrong catalog scope blocked");
sources=[Source("1000"),Source("6000")];
await Deny(l1,"1000",409,"HANDOFF_DISABLED","disabled feature blocks authorized user",enabled:false);
await Deny(l1,"6000",403,"SOURCE_FORBIDDEN","authorization precedes feature flag",enabled:false);
await Deny(l1,"1000",404,"HANDOFF_PERIOD_NOT_FOUND","nonpositive period blocked",period:0);
foreach(var (user,site,own,other,width,n) in new[]{(l1,"1000","AGBS-PRIVATE-001","CSS-PRIVATE-001",44,2),(l6,"6000","CSS-PRIVATE-001","AGBS-PRIVATE-001",31,1),(finance,"1000","AGBS-PRIVATE-001","CSS-PRIVATE-001",44,2),(finance,"6000","CSS-PRIVATE-001","AGBS-PRIVATE-001",31,1)})
{
 var h=Context(user);var before=reads;var f=await Download(h,site);
 Check(reads==before+1&&f.FileDownloadName==$"Import_{site}_2026-01.xlsx"&&f.ContentType==PoHandoffDownload.Xlsx&&!f.EnableRangeProcessing,$"{user.Roles[0]} {site} exact download contract");
 using var zip=new ZipArchive(new MemoryStream(f.FileContents));using var xml=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();var doc=XDocument.Load(xml);XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
 var rows=doc.Descendants(ns+"row").ToArray();var values=rows.Skip(1).SelectMany(r=>r.Elements(ns+"c")).Select(c=>c.Value).ToArray();
 Check(rows.Length==n+1&&rows[0].Elements(ns+"c").Count()==width&&values.Count(v=>v==own)==n&&!values.Contains(other)&&rows.Skip(1).All(r=>r.Elements(ns+"c").Single(c=>c.Attribute("r")!.Value.StartsWith("A")&&c.Attribute("r")!.Value.Skip(1).All(char.IsDigit)).Value==(site=="1000"?"AGBS":"CSS")),$"{user.Roles[0]} {site} isolated workbook contents");
 Check(h.Response.Headers.CacheControl.ToString()=="private, no-store"&&h.Response.Headers["X-Content-Type-Options"]=="nosniff"&&!h.Response.Headers.Keys.Any(k=>k.Contains("Batch",StringComparison.OrdinalIgnoreCase)||k.Contains("Count",StringComparison.OrdinalIgnoreCase)),$"{user.Roles[0]} {site} no cache or cross-site metadata");
}
backend=(id,ct)=>throw new PoImportFault(409,"HANDOFF_PO_UNKNOWN_SITE","CSS-PRIVATE-001 secret details");
var errorContext=Context(l1);try{await Download(errorContext);Check(false,"whole-batch error sanitized");}catch(PoImportFault e){Check(e.Status==409&&e.Code=="HANDOFF_PO_UNAVAILABLE"&&!e.Message.Contains("CSS")&&!e.Message.Contains("secret")&&errorContext.Response.Headers.CacheControl.ToString().Contains("no-store"),"whole-batch error sanitized");}
backend=(id,ct)=>throw new PoImportFault(404,"HANDOFF_PERIOD_NOT_FOUND","private details");await Deny(l1,"1000",404,"HANDOFF_PERIOD_NOT_FOUND","unknown period mapped",expectRead:true);
backend=(id,ct)=>Task.FromResult(data with {Rows=[b]});await Deny(l1,"1000",409,"HANDOFF_NO_SITE_ROWS","empty authorized partition no workbook",expectRead:true);
backend=(id,ct)=>Task.FromResult(data with {PeriodId=14});await Deny(l1,"1000",409,"HANDOFF_PO_UNAVAILABLE","mismatched reader period blocked",expectRead:true);
var bad=Row("AGBS","AGBS-PRIVATE-002");bad.ProductLine="-";backend=(id,ct)=>Task.FromResult(data with {Rows=[bad,b]});await Deny(l1,"1000",409,"HANDOFF_PO_UNAVAILABLE","generator roundtrip error sanitized",expectRead:true);
var actualController=new PoHandoffController(store,new PoDatabase("not a connection string"),new ConfigurationBuilder().Build(),NullLogger<PoHandoffController>.Instance);
actualController.ControllerContext=new ControllerContext{HttpContext=Context(l1)};
try{await actualController.Download("NK_1000",13,default);Check(false,"controller default disabled");}catch(PoImportFault e){Check(e.Code=="HANDOFF_DISABLED"&&e.Status==409,"controller default disabled");}
Check(typeof(PoImportsController).GetCustomAttribute<AuthorizeAttribute>()?.Policy=="FinanceBusiness","PO API retains named FinanceBusiness policy");
// Release-bound path: synthetic identities and ephemeral keys; no production key ring or SQL here.
var tokenService=new PoWorkbookReleaseToken(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
var releaseContent=PoHandoffReconciliation.FromFinance(13,data.Start,71,data.Rows);
var files=PoHandoffGenerator.Generate(13,71,data.Start,data.Rows).Sites;
PoReleasedWorkbook Released(string site)
{
    var c=releaseContent.Single(x=>x.SiteCode==site);
    return new(new(site=="1000"?101:102,13,data.Start,site,1,c.Profile,PoHandoffReconciliation.FingerprintVersion,c.Fingerprint,c.RowCount),files.Single(x=>x.SiteCode==site));
}
void InvalidMetadata(Action action,string name){try{action();}catch(InvalidDataException){Check(true,name);return;}Check(false,name);}
var r1000=Released("1000");var token=tokenService.Issue(r1000.Identity);
Check(tokenService.Read(token,13,"1000")==r1000.Identity,"protected workbook identity roundtrip");
InvalidMetadata(()=>tokenService.Read(token,14,"1000"),"wrong period token blocked");
InvalidMetadata(()=>tokenService.Read(token,13,"6000"),"wrong site token blocked");
InvalidMetadata(()=>tokenService.Read(token[..20]+(token[20]=='A'?'B':'A')+token[21..],13,"1000"),"tampered token blocked");
InvalidMetadata(()=>new PoWorkbookReleaseToken(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()).Read(token,13,"1000"),"wrong key blocked");
InvalidMetadata(()=>tokenService.Issue(r1000.Identity with{RowCount=0}),"empty release token blocked");
InvalidMetadata(()=>tokenService.Issue(r1000.Identity with{Fingerprint=new string('g',64)}),"invalid fingerprint blocked");
InvalidMetadata(()=>PoReleaseWorkbookMetadata.Read(r1000.File.Content!),"missing metadata blocked");
var bound=PoReleaseWorkbookMetadata.Attach(r1000.File.Content!,token);
Check(PoReleaseWorkbookMetadata.Read(bound)==token,"metadata chunk roundtrip");
InvalidMetadata(()=>PoReleaseWorkbookMetadata.Attach(bound,token),"double attachment blocked");
InvalidMetadata(()=>PoReleaseWorkbookMetadata.Attach(r1000.File.Content!,"invalid token"),"invalid metadata alphabet blocked");
byte[] Alter(byte[] input,Action<ZipArchive> change)
{
    using var ms=new MemoryStream();ms.Write(input);ms.Position=0;
    using(var zip=new ZipArchive(ms,ZipArchiveMode.Update,true))change(zip);
    return ms.ToArray();
}
InvalidMetadata(()=>PoReleaseWorkbookMetadata.Read(Alter(bound,z=>z.GetEntry("docProps/custom.xml")!.Delete())),"removed custom part blocked");
InvalidMetadata(()=>PoReleaseWorkbookMetadata.Read(Alter(bound,z=>{z.CreateEntry("DOCProps/custom.xml");})),"case variant duplicate part blocked");
int releaseReads=0;
Task<PoReleasedWorkbook> ReleaseRead(string site,int period,CancellationToken ct){releaseReads++;return Task.FromResult(Released(site));}
Task<FileContentResult> ReleaseDownload(UserProfile user,string site, bool enabled=true)=>PoHandoffDownload.ExecuteReleasedAsync(Context(user),store,"NK_"+site,13,enabled,ReleaseRead,tokenService.Issue,NullLogger.Instance,default);
foreach(var (user,site) in new[]{(l1,"1000"),(l6,"6000"),(admin,"1000"),(admin,"6000")})
{
    var f=await ReleaseDownload(user,site);var identity=tokenService.Read(PoReleaseWorkbookMetadata.Read(f.FileContents),13,site);
    Check(identity==Released(site).Identity&&f.FileDownloadName==Released(site).File.FileName,"release-bound download "+site);
    using var input=new MemoryStream(f.FileContents,false);
    var parsed=new FinanceLogistics.Infrastructure.LogisticsNk.NkFileParser().Parse(input,f.FileDownloadName!,"NK_"+site,
        new("SELECTED_MONTH",data.Start,data.Start.AddMonths(1),true,10000,site=="1000"?"WARNING":null),default,identity.Profile);
    var actual=PoHandoffReconciliation.FromLogistics(13,data.Start,"NK_"+site,identity.Profile,parsed);
    Check(parsed.Errors==0&&actual.Fingerprint==identity.Fingerprint&&PoHandoffReconciliation.Compare(releaseContent.Single(x=>x.SiteCode==site),actual).Equal,"metadata workbook exact parser roundtrip "+site);
}
try{await ReleaseDownload(admin,"1000",false);Check(false,"admin cannot bypass download lock");}catch(PoImportFault e){Check(e.Code=="HANDOFF_DISABLED","admin cannot bypass download lock");}
var previousReads=releaseReads;
try{await ReleaseDownload(l1,"6000");Check(false,"release path denies cross-site before SQL");}catch(IdentityFault e){Check(e.Status==403&&releaseReads==previousReads,"release path denies cross-site before SQL");}
try{await ReleaseDownload(l1,"1000",false);Check(false,"release path disabled before SQL");}catch(PoImportFault e){Check(e.Code=="HANDOFF_DISABLED"&&releaseReads==previousReads,"release path disabled before SQL");}
try{await PoHandoffDownload.ExecuteReleasedAsync(Context(l1),store,"NK_1000",13,true,(s,p,ct)=>Task.FromResult(Released("6000")),tokenService.Issue,NullLogger.Instance,default);Check(false,"wrong site result blocked");}catch(PoImportFault e){Check(e.Code=="HANDOFF_PO_UNAVAILABLE","wrong site result blocked");}
Console.WriteLine($"Completed {count} PO Handoff download checks. In-process only; release token and workbook envelope tested; HTTP and SQL concurrency remain separate.");
public class Proxy:DispatchProxy
{
 public Func<MethodInfo,object?[]?,object?> Handler=null!;
 protected override object? Invoke(MethodInfo? m,object?[]? a)=>Handler(m!,a);
 public static T Make<T>(Func<MethodInfo,object?[]?,object?> handler) where T:class{var p=Create<T,Proxy>();((Proxy)(object)p).Handler=handler;return p;}
}
