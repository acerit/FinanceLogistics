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
var l1=User(AccessRules.Logistics,["1000"]);var l6=User(AccessRules.Logistics,["6000"]);var finance=User(AccessRules.Finance,["1000","6000"]);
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
await Deny(User(AccessRules.SystemAdmin,["1000"]),"1000",403,"SOURCE_FORBIDDEN","admin only blocked");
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
Check(typeof(PoImportsController).GetCustomAttribute<AuthorizeAttribute>()?.Policy=="FinanceBusiness","original PO API retains Finance-only policy");
Console.WriteLine($"Completed {count} PO Handoff download checks. In-process only; HTTP authentication, SQL positive path and C4 reconciliation remain separate.");
public class Proxy:DispatchProxy
{
 public Func<MethodInfo,object?[]?,object?> Handler=null!;
 protected override object? Invoke(MethodInfo? m,object?[]? a)=>Handler(m!,a);
 public static T Make<T>(Func<MethodInfo,object?[]?,object?> handler) where T:class{var p=Create<T,Proxy>();((Proxy)(object)p).Handler=handler;return p;}
}
