using System.IO.Compression;
using System.Xml.Linq;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using FinanceLogistics.Infrastructure.LogisticsNk;

var checks=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);checks++;}
void Reject(Action action,string name){try{action();}catch(InvalidDataException){Check(true,name);return;}Check(false,name);}
var start=new DateOnly(2026,1,1);
PoUpdateLine Row(string source="AGBS",long batch=71,DateOnly? date=null)=>new(){BatchId=batch,SourceCodeText=source,TransactionDate=date??new DateOnly(2026,1,5),ReceiptNumber="00000123",PoNumber="000090",PoLineReference="01",PoCurrency="USD",ReceiptQuantity=0,PoUnitPrice=123456789012345.12345m,PoRateDate=new(2025,12,31),PoRate=25000m,ReceiptRate=25001m,ReceiptRateDate=new(2026,1,4),PurchaseFunctionalAmount=-123.456m,InvoiceNumber="=0000123",InvoiceFunctionalAmount=0,InvoiceAmount=1.23456789m,LineDescription="Synthetic & <test>",ProductLine="0007"};
PoHandoffResult Build(params PoUpdateLine[] rows)=>PoHandoffGenerator.Generate(13,71,start,rows);
var a=Row();var b=Row("CSS");b.ProductLine=null;
var result=Build(a,b,a);
Check(result.PeriodId==13&&result.SourceBatchId==71&&result.PeriodStart==start,"trace metadata");
Check(result.Sites.Count==2&&result.Sites[0].RowCount==2&&result.Sites[1].RowCount==1,"site split and duplicate retained");
foreach(var f in result.Sites)
{
 var profile=NkSourceProfiles.Get("NK_"+f.SiteCode,f.Profile);
 using var stream=new MemoryStream(f.Content!);using var zip=new ZipArchive(stream);
 using var xml=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();var doc=XDocument.Load(xml);XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
 var rows=doc.Descendants(ns+"row").ToArray();
 Check(rows[0].Elements(ns+"c").Select(c=>c.Value).SequenceEqual(profile.HeaderRows[0])&&profile.Width==(f.SiteCode=="1000"?44:31),f.SiteCode+" exact NK headers");
 Check(rows.Skip(1).All(row=>row.Elements(ns+"c").All(c=>c.Attribute("t")?.Value=="inlineStr"))&&!doc.Descendants(ns+"f").Any()&&!zip.Entries.Any(e=>e.FullName.Contains("externalLink")),f.SiteCode+" literal text only and no external links");
 Check(rows.Skip(1).All(row=>row.Elements(ns+"c").All(c=>((string)c.Attribute("r")!).TakeWhile(char.IsLetter).Count()==1&&((string)c.Attribute("r")!)[0]<='R')),f.SiteCode+" Logistics columns blank");
 Check(rows.Length==f.RowCount+1&&rows[1].Elements(ns+"c").Single(c=>(string?)c.Attribute("r")=="B2").Value=="00000123"&&rows[1].Elements(ns+"c").Single(c=>(string?)c.Attribute("r")=="E2").Value=="0"&&rows[1].Elements(ns+"c").Single(c=>(string?)c.Attribute("r")=="F2").Value=="123456789012345.12345",f.SiteCode+" exact zero identifiers and decimal");
 Check(rows[1].Elements(ns+"c").Single(c=>(string?)c.Attribute("r")=="N2").Value=="=0000123"&&(f.SiteCode=="1000"?rows[1].Elements(ns+"c").Single(c=>(string?)c.Attribute("r")=="R2").Value=="0007":!rows[1].Elements(ns+"c").Any(c=>(string?)c.Attribute("r")=="R2")),f.SiteCode+" literal formula-like identifier and nullable Product Line");
 Check(f.FileName==$"Import_{f.SiteCode}_2026-01.xlsx",f.SiteCode+" period file name");
}
var one=Build(a);Check(one.Sites[1].RowCount==0&&one.Sites[1].Content is null,"no rows is not a blank submission");
Reject(()=>Build(),"empty selection blocked");
Reject(()=>Build(a,Row("UNKNOWN")),"unknown site blocks entire handoff");
Reject(()=>Build(Row(batch:72)),"wrong batch blocked");
Reject(()=>Build(Row(date:new(2026,2,1))),"exclusive end blocked");
Reject(()=>PoHandoffGenerator.Generate(13,71,new(2026,1,2),[a]),"partial month blocked");
var wrong=Row();wrong.SourceCode="NK_1000";Reject(()=>Build(wrong),"wrong source blocked");
var missing=Row();missing.TransactionDate=null;Reject(()=>Build(missing),"missing date blocked");
var bad=Row();bad.ProductLine="-";Reject(()=>Build(bad),"lossy parser roundtrip blocked");
Check(Build(Row("agbs")).Sites[0].RowCount==1,"case insensitive source mapping");
if(args.Length!=2)throw new InvalidDataException("Provide the verified real PO workbook path and a new evidence output directory.");
var output=Path.GetFullPath(args[1]);
if(Directory.Exists(output)||File.Exists(output))throw new InvalidDataException("Evidence output must not exist.");
Directory.CreateDirectory(output);
foreach(var f in result.Sites)File.WriteAllBytes(Path.Combine(output,"DEMO_ONLY_"+f.FileName),f.Content!);
using(var input=File.OpenRead(args[0]))
{
 var parsed=new PoFileParser().Parse(input,args[0],start,start.AddMonths(1),profile:PoProfile.FinanceProductLineCode);
 Check(parsed.Errors==0&&parsed.Rows.Count==5&&parsed.Rows.All(x=>x.Line!=null),"real PO fixture parsed");
 var real=parsed.Rows.Select(x=>x.Line!).ToArray();foreach(var row in real)row.BatchId=71;
 var handoff=Build(real);
 Check(handoff.Sites[0].RowCount==5&&handoff.Sites[0].Content!=null&&handoff.Sites[1].RowCount==0&&handoff.Sites[1].Content==null,"real PO fixture all AGBS; no invented CSS data");
 File.WriteAllBytes(Path.Combine(output,"REAL_REFERENCE_TEST_ONLY_"+handoff.Sites[0].FileName),handoff.Sites[0].Content!);
}
Console.WriteLine($"Completed {checks} PO Handoff checks. Offline generator only; authorization, batch selection and persistence are separate.");
