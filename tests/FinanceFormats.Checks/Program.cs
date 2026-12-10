using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FinanceLogistics.Infrastructure.FinanceSources;
using FinanceLogistics.Infrastructure.Imports;
using NPOI.HSSF.UserModel;
using NPOI.SS.UserModel;

var start=new DateOnly(2026,1,1);var end=start.AddMonths(1);var policy=new FinanceParsePolicy("SELECTED_MONTH",start,end,false);int checks=0;
void Check(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("PASS: "+name);checks++;}
string Q(string s)=>"\""+s.Replace("\"","\"\"")+"\"";
MemoryStream Csv(IEnumerable<string[]> lines)=>new(Encoding.UTF8.GetBytes(string.Join("\r\n",lines.Select(l=>string.Join(",",l.Select(Q))))));
MemoryStream Xls(string sheetName,IEnumerable<(int Row,string[] Values)> rows,bool formula=false)
{
    using var book=new HSSFWorkbook();var sheet=book.CreateSheet(sheetName);
    foreach(var item in rows){var row=sheet.CreateRow(item.Row-1);for(int i=0;i<item.Values.Length;i++)if(!string.IsNullOrEmpty(item.Values[i]))row.CreateCell(i).SetCellValue(item.Values[i]);}
    if(formula)sheet.GetRow(sheet.LastRowNum).CreateCell(0).SetCellFormula("1+1");
    var output=new MemoryStream();book.Write(output,true);output.Position=0;return output;
}
MemoryStream OpenXml(string sheetName,IEnumerable<(int Row,string[] Values)> rows,bool macro)
{
    XNamespace x="http://schemas.openxmlformats.org/spreadsheetml/2006/main",r="http://schemas.openxmlformats.org/officeDocument/2006/relationships",rel="http://schemas.openxmlformats.org/package/2006/relationships",c="http://schemas.openxmlformats.org/package/2006/content-types";
    var result=new MemoryStream();
    using(var z=new ZipArchive(result,ZipArchiveMode.Create,true)){
        void Add(string name,XElement content){using var stream=z.CreateEntry(name).Open();content.Save(stream);}
        string Label(int col){var text="";for(int n=col;n>0;n=(n-1)/26)text=(char)('A'+(n-1)%26)+text;return text;}
        Add("[Content_Types].xml",new XElement(c+"Types",new XElement(c+"Override",new XAttribute("PartName","/xl/workbook.xml"),new XAttribute("ContentType",macro?"application/vnd.ms-excel.sheet.macroEnabled.main+xml":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"))));
        Add("xl/workbook.xml",new XElement(x+"workbook",new XElement(x+"sheets",new XElement(x+"sheet",new XAttribute("name",sheetName),new XAttribute(r+"id","r1")))));
        Add("xl/_rels/workbook.xml.rels",new XElement(rel+"Relationships",new XElement(rel+"Relationship",new XAttribute("Id","r1"),new XAttribute("Type",r.NamespaceName+"/worksheet"),new XAttribute("Target","worksheets/sheet1.xml"))));
        Add("xl/worksheets/sheet1.xml",new XElement(x+"worksheet",new XElement(x+"sheetData",rows.Select(row=>new XElement(x+"row",new XAttribute("r",row.Row),row.Values.Select((v,i)=>new XElement(x+"c",new XAttribute("r",Label(i+1)+row.Row),new XAttribute("t","inlineStr"),new XElement(x+"is",new XElement(x+"t",v)))))))));
    }
    result.Position=0;return result;
}
var fp=new FinanceFileParser();
foreach(var p in FinanceSourceProfiles.Registered.Where(x=>x.Code is "AP_ORACLE_XXAPR017_V1" or "RA_ORACLE_XXARR019_V3_MONTHLY" or "PAYMENT_ORACLE_XXAPR015_V1" or "EX_VND_WORKBOOK_V2" or "EX_USD_WORKBOOK_V2"))
{
    string[] Header(bool csv){var a=new string[p.Width];Array.Fill(a,"");foreach(var f in p.Fields)a[(csv?f.Column:f.HeaderColumn)-1]=f.Header;return a;}
    string[] Data(){var a=new string[p.Width];Array.Fill(a,"");foreach(var f in p.Fields)a[f.Column-1]=f.Kind switch {FinanceFieldKind.Date=>"2026-01-01",FinanceFieldKind.Number=>"125",FinanceFieldKind.Currency=>"USD",FinanceFieldKind.Identifier=>"00042",_=>f.Property=="VoidStatus"?"N":f.Property=="InvoiceStatus"?"Validated":"DEMO"};return a;}
    var data=Data();var footer=new string[p.Width];Array.Fill(footer,"");footer[0]="End of Report";var isSpr=p.SourceCode=="SUPPLIER_PAYMENT_REGISTER";
    var csvRows=new List<string[]>{Header(true),data};if(isSpr)csvRows.Add(footer);
    using(var input=Csv(csvRows)){var parsed=fp.Parse(input,"demo.csv",p.SourceCode,policy,profileCode:p.Code);Check(parsed.Errors==0&&parsed.Rows.Count(x=>x.Line!=null)==1,p.SourceCode+" CSV valid");}
    var excelRows=new List<(int,string[])>{(p.HeaderStart,Header(false)),(p.DataStart,data)};if(isSpr)excelRows.Add((p.DataStart+1,footer));
    using(var input=Xls(p.Sheet,excelRows)){var parsed=fp.Parse(input,"demo.xls",p.SourceCode,policy,profileCode:p.Code);Check(parsed.Errors==0&&parsed.Rows.Count(x=>x.Line!=null)==1,p.SourceCode+" XLS valid");}
    foreach(var ext in new[]{".xlsx",".xlsm"})using(var input=OpenXml(p.Sheet,excelRows,ext==".xlsm")){var parsed=fp.Parse(input,"demo"+ext,p.SourceCode,policy,profileCode:p.Code);Check(parsed.Errors==0&&parsed.Rows.Count(x=>x.Line!=null)==1,p.SourceCode+" "+ext+" valid");}
    data[p.Fields.Single(f=>f.Property==p.CoverageProperty).Column-1]="2026-02-01";
    using(var input=Csv(csvRows)){var parsed=fp.Parse(input,"demo.csv",p.SourceCode,policy,profileCode:p.Code);Check(parsed.Errors>0&&parsed.Issues.Any(x=>x.Code=="WRONG_COVERAGE"),p.SourceCode+" CSV wrong period");}
    using(var input=Xls(p.Sheet,excelRows)){var parsed=fp.Parse(input,"demo.xls",p.SourceCode,policy,profileCode:p.Code);Check(parsed.Errors>0&&parsed.Issues.Any(x=>x.Code=="WRONG_COVERAGE"),p.SourceCode+" XLS wrong period");}
    foreach(var ext in new[]{".xlsx",".xlsm"})using(var input=OpenXml(p.Sheet,excelRows,ext==".xlsm")){var parsed=fp.Parse(input,"demo"+ext,p.SourceCode,policy,profileCode:p.Code);Check(parsed.Errors>0&&parsed.Issues.Any(x=>x.Code=="WRONG_COVERAGE"),p.SourceCode+" "+ext+" wrong period");}
}
var po=new PoFileParser();var header=PoProfile.HeadersFor(PoProfile.FinanceProductLineCode);var poData=new[]{"AGBS","00042","2026-01-01","00013","1","125","1","USD","2026-01-01","1","1","2026-01-01","125","00011","125","125","DEMO","PL"};
ParsedPoFile Parse(Stream s,string ext)=>po.Parse(s,"demo"+ext,start,end,profile:PoProfile.FinanceProductLineCode);
using(var s=Csv(new[]{header,poData})){var r=Parse(s,".csv");Check(r.Errors==0&&r.Rows.Single().Line?.ReceiptNumber=="00042"&&r.Rows.Single().SheetName=="CSV","PO CSV preserves id and coordinates");}
using(var s=Xls("PO update",new[]{(1,header),(2,poData)})){var r=Parse(s,".xls");Check(r.Errors==0&&r.Rows.Single().Line?.ReceiptNumber=="00042","PO XLS preserves id");}
foreach(var ext in new[]{".xlsx",".xlsm"})using(var s=OpenXml("PO update",new[]{(1,header),(2,poData)},ext==".xlsm"))Check(Parse(s,ext).Errors==0,"PO "+ext+" valid");
using(var s=OpenXml("PO update",new[]{(1,header),(2,poData)},false))Check(Parse(s,".xlsm").Errors>0,"XLSX renamed XLSM blocked");
using(var s=OpenXml("PO update",new[]{(1,header),(2,poData)},true))Check(Parse(s,".xlsx").Errors>0,"XLSM renamed XLSX blocked");
using(var s=Xls("PO update",new[]{(1,header),(2,poData)},true))Check(Parse(s,".xls").Issues.Any(i=>i.Code=="XLS_FORMULA_UNSUPPORTED"),"XLS formula blocked");
using(var s=Csv(new[]{header,poData}))Check(Parse(s,".xls").Errors>0,"CSV disguised as XLS blocked");
using(var s=Csv(new[]{header,poData[..17]}))Check(Parse(s,".csv").Errors>0,"CSV wrong width blocked");
using(var s=new MemoryStream(new byte[]{208,207,17,224,161,177,26,225,0,0}))Check(Parse(s,".xlsx").Errors>0,"OLE disguised as XLSX blocked");
poData[2]="2026-02-01";
foreach(var ext in new[]{".xlsx",".xlsm",".xls",".csv"})using(var s=ext==".csv"?Csv(new[]{header,poData}):ext==".xls"?Xls("PO update",new[]{(1,header),(2,poData)}):OpenXml("PO update",new[]{(1,header),(2,poData)},ext==".xlsm"))Check(Parse(s,ext).Issues.Any(i=>i.Code=="WRONG_PERIOD"),"PO "+ext+" wrong period");
Console.WriteLine($"Completed {checks} Finance format checks.");Console.WriteLine("FINANCE_FORMATS_CHECKS_PASS");
