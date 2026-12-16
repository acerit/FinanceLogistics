using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.FinanceSources;

if(args.Length>0 && args[0]=="--po-export-http") return await PoExportHttpChecks.RunAsync(args);
if(args.Length>0 && args[0]=="--po-export-handoff-offline") return PoExportHttpChecks.HandoffOffline();
if(args.Length>0 && args[0]=="--po-export-handoff-http") return await PoExportHttpChecks.HandoffHttpAsync(args);
var parser=new FinanceFileParser();var checks=0;
// Arbitrary private SPR input: no hardcoded file hash or row count, no DB write.
// Output is limited to technical counts/codes/coordinates. Do not print cell values.
if(args.Length>0&&args[0]=="--spr-private-file")
{
    if(args.Length!=4||!DateOnly.TryParseExact(args[2]+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var privateStart)
        ||!int.TryParse(args[3],NumberStyles.Integer,CultureInfo.InvariantCulture,out var privateExpected)||privateExpected<1)
    {Console.WriteLine("SPR_PRIVATE_USAGE: --spr-private-file <xlsx> <yyyy-MM> <expected-data-rows>");return 3;}
    try
    {
        using var input=new FileStream(args[1],FileMode.Open,FileAccess.Read,FileShare.Read);
        var result=parser.Parse(input,"supplier"+Path.GetExtension(args[1]).ToLowerInvariant(),"SUPPLIER_PAYMENT_REGISTER",
            new FinanceParsePolicy("SELECTED_MONTH",privateStart,privateStart.AddMonths(1),false),profileCode:"PAYMENT_ORACLE_XXAPR015_V1");
        var typed=result.Rows.Count(r=>r.Line is not null);
        var persist=result.Rows.Count(r=>SqlFinanceJobProcessor.ShouldPersistRaw("SUPPLIER_PAYMENT_REGISTER",r.Kind));
        var payee=result.Rows.Count(r=>r.Line?.GetValueOrDefault("PayeeName") is string name&&!string.IsNullOrWhiteSpace(name));
        var payeeX=result.Rows.Where(r=>r.Kind=="DATA"&&r.SheetName=="XXAPR015___Supplier_Payment_Re_").Where(r=>r.Cells.Any(c=>c.Ordinal==24&&!string.IsNullOrWhiteSpace(c.Text))).ToArray();
        var mappedX=payeeX.Count(r=>r.Line?.GetValueOrDefault("PayeeName") is string name&&name==r.Cells.Single(c=>c.Ordinal==24).Text?.Trim());
        Console.WriteLine("=== SPR_PRIVATE_DIAGNOSTIC_BEGIN ===");
        Console.WriteLine($"DataRows={result.DataRows}; TypedRows={typed}; Errors={result.Errors}; Warnings={result.Warnings}; Subtotal={result.Rows.Count(r=>r.Kind=="SUBTOTAL")}; Footer={result.Rows.Count(r=>r.Kind=="FOOTER")}; RawPersistenceCandidates={persist}");
        Console.WriteLine($"ExpectedRows={privateExpected}; NonblankPayeeNames={payee}; PhysicalXNonblank={payeeX.Length}; XMappedExactly={mappedX}");
        foreach(var g in result.Issues.GroupBy(i=>new{i.Severity,i.Code}).OrderBy(g=>g.Key.Severity).ThenBy(g=>g.Key.Code))Console.WriteLine($"{g.Key.Severity} {g.Key.Code} Count={g.Count()}");
        foreach(var g in result.Issues.Where(i=>i.Code=="UNMAPPED_CELL").Select(i=>System.Text.RegularExpressions.Regex.Match(i.Message??"",@"^([A-Z]{1,3})([1-9][0-9]{0,6}):")).GroupBy(m=>m.Success?m.Groups[1].Value:"UNKNOWN"))
            Console.WriteLine($"UNMAPPED_COLUMN={g.Key}; Count={g.Count()}");
        bool ok=result.Errors==0&&result.DataRows==privateExpected&&typed==privateExpected&&persist==privateExpected&&mappedX==payeeX.Length;
        Console.WriteLine(ok?"HF41_SPR_PRIVATE_PARSER_PASS":"HF41_SPR_PRIVATE_REVIEW_REQUIRED");
        Console.WriteLine("=== SPR_PRIVATE_DIAGNOSTIC_END ===");return ok?0:2;
    }
    catch(IOException e){Console.WriteLine($"SPR_PRIVATE_IO_ERROR HRESULT=0x{e.HResult:X8}");return 3;}
    catch(UnauthorizedAccessException e){Console.WriteLine($"SPR_PRIVATE_ACCESS_ERROR HRESULT=0x{e.HResult:X8}");return 3;}
    catch(Exception e){Console.WriteLine("SPR_PRIVATE_DIAGNOSTIC_EXCEPTION "+e.GetType().Name);return 3;}
}
var policy=new FinanceParsePolicy("EXPLICIT_RANGE",new(2026,1,1),new(2027,1,1),true);
void Check(bool value,string name){if(!value)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);checks++;}
ParsedFinanceFile Parse(FinanceSourceProfile profile,Dictionary<int,Dictionary<int,Cell>> rows,FinanceParsePolicy? p=null,string extension=".xlsx")
{using var stream=Fixture.Write(profile,rows);return parser.Parse(stream,"fixture"+extension,profile.SourceCode,p??policy,profileCode:profile.Code);}
// Monthly RA coverage: identical layout, intentionally different date from legacy V1.
{
 var p=FinanceSourceProfiles.MonthlyRa; var oldRa=FinanceSourceProfiles.Get(p.SourceCode);
 var monthPolicy=new FinanceParsePolicy("SELECTED_MONTH",new(2026,2,1),new(2026,3,1),false);
 var rows=Fixture.Rows(p); var apply=p.Fields.Single(f=>f.Property=="ApplyDate").Column;
 var gl=p.Fields.Single(f=>f.Property=="ApplyGlDate").Column;
 rows[p.DataStart][apply]=new("31/01/2026"); rows[p.DataStart][gl]=new("01/02/2026");
 Check(Parse(p,rows,monthPolicy).Errors==0,"Monthly RA uses Apply GL Date, not Apply Date");
 Check(Parse(oldRa,rows,monthPolicy).Issues.Any(i=>i.Code=="WRONG_COVERAGE"),"Legacy RA still uses Apply Date");
 rows[p.DataStart][gl]=new("01/03/2026");
 Check(Parse(p,rows,monthPolicy).Issues.Any(i=>i.Code=="WRONG_COVERAGE"),"Monthly RA rejects exclusive end");
 rows[p.DataStart][gl]=new(null);
 Check(Parse(p,rows,monthPolicy).Issues.Any(i=>i.Severity=="ERROR"&&i.Code=="REQUIRED"),"Monthly RA requires GL date");
 var json="{\"requiredProfile\":\"RA_ORACLE_XXARR019_V2_MONTHLY\"}";
 FinanceSourcePolicy.RequireMonthlyProfile(json,p,monthPolicy);
 try { FinanceSourcePolicy.RequireMonthlyProfile(json,oldRa,monthPolicy); Check(false,"Monthly RA rejects legacy selection"); }
 catch(PoImportFault) { Check(true,"Monthly RA rejects legacy selection"); }
}
// R1.04.A2: preserve legacy contracts; corrected Oracle header is a separate monthly profile.
{
 var p=FinanceSourceProfiles.CorrectedMonthlyRa; var v2=FinanceSourceProfiles.MonthlyRa; var v1=FinanceSourceProfiles.Get(p.SourceCode);
 var m=new FinanceParsePolicy("SELECTED_MONTH",new(2026,2,1),new(2026,3,1),false);
 var rows=Fixture.Rows(p);
 Check(p.Width==29 && p.Fields.Length==29 && p.Fields.Single(f=>f.Property=="ReceiptDate").Header=="Receipt Date" && v2.Fields.Single(f=>f.Property=="ReceiptDate").Header=="Reeipt Date" && v1.Fields.Single(f=>f.Property=="ReceiptDate").Header=="Reeipt Date","RA V3 corrected header, legacy headers unchanged");
 Check(FinanceSourceProfiles.Get(p.SourceCode,p.Code)==p && FinanceSourceProfiles.Get(p.SourceCode,v2.Code)==v2,"RA V3 and V2 separately registered");
 rows[p.DataStart][16]=new("31/01/2026"); rows[p.DataStart][24]=new("01/02/2026");
 Check(Parse(p,rows,m).Errors==0 && Parse(p,rows,m).Rows.Count(r=>r.Line is not null)==2,"RA V3 uses Apply GL Date, not Apply Date");
 using(var input=Fixture.Write(p,rows)) Check(parser.Parse(input,"fixture.xlsx",p.SourceCode,m,profileCode:v2.Code).Issues.Any(i=>i.Code=="HEADER_MISMATCH"),"RA V2 rejects corrected V3 header");
 using(var input=Fixture.Write(v2,Fixture.Rows(v2))) Check(parser.Parse(input,"fixture.xlsx",p.SourceCode,m,profileCode:p.Code).Issues.Any(i=>i.Code=="HEADER_MISMATCH"),"RA V3 rejects old V2 header");
 rows[p.DataStart][24]=new("01/03/2026");
 var outside=Parse(p,rows,m);
 Check(outside.DataRows==2 && outside.Rows[0].Line is null && outside.Issues.Any(i=>i.Code=="WRONG_COVERAGE"),"RA V3 rejects exclusive end and retains raw row");
 rows[p.DataStart][24]=new(null);
 Check(Parse(p,rows,m).Issues.Any(i=>i.Code=="REQUIRED"),"RA V3 requires Apply GL Date");
 Check(Parse(p,Fixture.Rows(p),m with {PeriodMode="EXPLICIT_RANGE"}).Issues.Any(i=>i.Code=="PERIOD_POLICY_UNSUPPORTED"),"RA V3 rejects explicit range");
 Check(Parse(p,Fixture.Rows(p),m with {EndExclusive=new(2026,2,20)}).Issues.Any(i=>i.Code=="PERIOD_POLICY_UNSUPPORTED"),"RA V3 rejects partial month");
 var json=System.Text.Json.JsonSerializer.Serialize(new {requiredProfile=p.Code});
 FinanceSourcePolicy.RequireMonthlyProfile(json,p,m);Check(true,"RA V3 accepts bound month policy");
 bool Rejected(string j,FinanceSourceProfile profile,FinanceParsePolicy pp){try{FinanceSourcePolicy.RequireMonthlyProfile(j,profile,pp);return false;}catch(PoImportFault e){return e.Code=="MONTHLY_PROFILE_REQUIRED";}}
 Check(Rejected("{}",p,m)&&Rejected(json,v2,m)&&Rejected(json,p,m with {PeriodMode="YEAR_TO_PERIOD"})&&Rejected(json,p,m with {Start=new(2026,2,2)}),"RA V3 rejects missing binding, wrong profile and non-month policy");
 string FrozenOptions(string end)=>System.Text.Json.JsonSerializer.Serialize(new {sourceCode=p.SourceCode,profile=p.Code,periodMode=m.PeriodMode,startDate="2026-02-01",endDateExclusive=end,allowCachedAmountFormulas=false,maxRows=10000,templateDefinition=new {profile=p.Code,schemaVersion=1}});
 Check(FinanceSourcePolicy.Frozen(FrozenOptions("2026-03-01"),p)==m,"RA V3 frozen policy roundtrip");
 bool badFrozen=false;try{FinanceSourcePolicy.Frozen(FrozenOptions("2026-02-20"),p);}catch(InvalidOperationException){badFrozen=true;}
 Check(badFrozen,"RA V3 rejects partial frozen month");
}
foreach(var profile in FinanceSourceProfiles.All)
{
 var rows=Fixture.Rows(profile);var parsed=Parse(profile,rows);
 Check(parsed.Errors==0&&parsed.DataRows==2&&parsed.Rows.Count(r=>r.Line is not null)==2,$"{profile.SourceCode} valid layout -> 2 typed");
 var row=parsed.Rows.First(x=>x.Kind=="DATA");var identifier=profile.Fields.First(x=>x.Kind==FinanceFieldKind.Identifier);
 Check((string?)row.Line![identifier.Property]=="000123",$"{profile.SourceCode} preserves leading zeros");
 var date=profile.Fields.First(x=>x.Property==profile.CoverageProperty);
 rows[profile.DataStart][date.Column]=new("31/02/2026");parsed=Parse(profile,rows);
 Check(parsed.Issues.Any(x=>x.Code=="INVALID_DATE"&&x.RecordNumber==profile.DataStart),$"{profile.SourceCode} invalid date locates row/column");
 Check(parsed.Rows.First(x=>x.Kind=="DATA").Line is null,$"{profile.SourceCode} invalid row stays raw, not typed");
 rows=Fixture.Rows(profile);rows[profile.HeaderStart][profile.Fields[0].HeaderColumn]=new("Wrong header");
 Check(Parse(profile,rows).Issues.Any(x=>x.Code=="HEADER_MISMATCH"),$"{profile.SourceCode} wrong header rejected");
 rows=Fixture.Rows(profile);Check(Parse(profile,rows,extension:".xls").Errors>0,$"{profile.SourceCode} legacy extension not silently accepted");
 rows=Fixture.Rows(profile);parsed=Parse(profile,rows,policy with{Start=new(2026,3,1)});
 Check(parsed.Issues.Any(x=>x.Code=="WRONG_COVERAGE"),$"{profile.SourceCode} date coverage enforced, not dropped");
}
// HF4: explicit manual XLSX fallback, same typed schema and strict month.
foreach(var profile in new[]{FinanceSourceProfiles.Get("AP_REPORT","AP_ORACLE_XXAPR017_V1"),FinanceSourceProfiles.Get("SUPPLIER_PAYMENT_REGISTER","PAYMENT_ORACLE_XXAPR015_V1"),FinanceSourceProfiles.CorrectedMonthlyRa,FinanceSourceProfiles.Get("EX_USD","EX_USD_WORKBOOK_V2"),FinanceSourceProfiles.Get("EX_VND","EX_VND_WORKBOOK_V2")})
{
    var manual=FinanceSourceProfiles.ManualInput(profile);
    var rows=Fixture.Rows(manual);
    if(profile.SourceCode=="SUPPLIER_PAYMENT_REGISTER"){rows.Remove(manual.DataStart+2);rows.Remove(manual.DataStart+3);}
    var month=new FinanceParsePolicy("SELECTED_MONTH",new(2026,2,1),new(2026,3,1),false);
    var parsed=Parse(manual,rows,month);
    Check(parsed.Errors==0&&parsed.DataRows==2&&parsed.Rows.Count(x=>x.Line is not null)==2&&parsed.Issues.Any(x=>x.Code=="MANUAL_INPUT_RECONCILE"),$"{profile.SourceCode} manual input maps to typed rows with reconciliation warning");
    Check(Parse(manual,rows,month with {Start=new(2026,3,1),EndExclusive=new(2026,4,1)}).Issues.Any(x=>x.Code=="WRONG_COVERAGE"),$"{profile.SourceCode} manual input enforces selected month");
    Check(Parse(manual,rows,month with {PeriodMode="EXPLICIT_RANGE"}).Issues.Any(x=>x.Code=="PERIOD_POLICY_UNSUPPORTED"),$"{profile.SourceCode} manual input rejects nonmonthly policy");
    rows[1][manual.Fields[0].HeaderColumn]=new("Wrong header");
    Check(Parse(manual,rows,month).Issues.Any(x=>x.Code=="HEADER_MISMATCH"),$"{profile.SourceCode} manual input rejects header changes");
}
var ap=FinanceSourceProfiles.Get("AP_REPORT");var a=Fixture.Rows(ap);
a[ap.DataStart][7]=new("000077","str","\"000077\"");
var good=Parse(ap,a);Check(good.Errors==0&&(string?)good.Rows[0].Line!["InvoiceNumber"]=="000077","AP literal formula cache matched");
a[ap.DataStart][7]=new("WRONG","str","\"000077\"");Check(Parse(ap,a).Issues.Any(x=>x.Code=="FORMULA_CACHE_MISMATCH"),"AP mismatched literal cache rejected");
a[ap.DataStart][7]=new(null,"str","\"000077\"");Check(Parse(ap,a).Issues.Any(x=>x.Code=="FORMULA_CACHE_MISSING"),"AP missing cache rejected");
a=Fixture.Rows(ap);a[ap.DataStart][11]=new(null);good=Parse(ap,a);Check(good.Rows[0].Line!["WithheldAmount"] is null,"AP blank withheld stays null not zero");
a[ap.DataStart][8]=new("-100.12","n");good=Parse(ap,a);Check(good.Errors==0&&good.Issues.Any(x=>x.Code=="NEGATIVE_VALUE")&&(decimal?)good.Rows[0].Line!["InvoiceGrossAmount"]==-100.12m,"AP credit amount retained with warning");
a=Fixture.Rows(ap);a[ap.DataStart+1]=new(a[ap.DataStart]);good=Parse(ap,a);Check(good.DataRows==2&&good.Issues.Any(x=>x.Code=="DUPLICATE_ROW"),"Duplicate content retained with warning, no dedupe");
a=Fixture.Rows(ap);a[ap.DataStart][7]=new("000077","str","\"000077\"","shared","0",$"G{ap.DataStart}:G{ap.DataStart+1}");a[ap.DataStart+1][7]=new("000077","str","","shared","0");
good=Parse(ap,a);Check(good.Errors==0&&(string?)good.Rows[1].Line!["InvoiceNumber"]=="000077"&&good.Rows[1].Cells.Single(x=>x.Ordinal==7).FormulaOrigin==$"G{ap.DataStart}","Shared literal resolved only in original same-column range");
a[ap.DataStart+1][7]=new("000077","str","","shared","99");Check(Parse(ap,a).Issues.Any(x=>x.Code=="FORMULA_UNSUPPORTED"),"Unknown shared group rejected");
a=Fixture.Rows(ap);a[ap.DataStart][3]=new("1234567890123456","n");Check(Parse(ap,a).Issues.Any(x=>x.Code=="IDENTIFIER_PRECISION"),"Numeric identifier beyond Excel 15 digits rejected");
Check(FinanceFileParser.TryExactDecimal("0.30000000000000004",out var exact)&&exact==0.30000000000000004m,"Decimal reads XML lexeme without double rounding");
Check(!FinanceFileParser.TryExactDecimal("0.1234567890123456789",out _),"Decimal scale overflow blocked");
Check(!FinanceFileParser.TryExactDecimal("99999999999999999999.999999999999999999",out _),".NET decimal rounding blocked by exact comparison");
Check(!FinanceFileParser.TryExactDecimal("1,234.56",out _),"Ambiguous grouped number rejected");
Check(FinanceFileParser.TryExactDecimal("1.25E-5",out exact)&&exact==0.0000125m,"Scientific numeric lexeme expanded exactly");
var supplier=FinanceSourceProfiles.Get("SUPPLIER_PAYMENT_REGISTER");var s=Fixture.Rows(supplier);good=Parse(supplier,s);
Check(good.Rows.Count==4&&good.DataRows==2&&good.Rows.Count(x=>x.Kind=="SUBTOTAL")==1&&good.Rows.Count(x=>x.Kind=="FOOTER")==1,"Supplier subtotal/footer raw preserved, no typed duplication");
Check((string?)good.Rows[0].Line!["PayeeName"]=="TEST PayeeName","Supplier Payee header Z reads data Y");
s[supplier.DataStart][26]=new("unexpected moved Payee");Check(Parse(supplier,s).Issues.Any(x=>x.Severity=="ERROR"&&x.Code=="UNMAPPED_CELL"),"Supplier changed merged-column layout blocks confirmation");
s=Fixture.Rows(supplier);s[supplier.DataStart][24]=new("Y");good=Parse(supplier,s);Check(good.Errors==0&&good.DataRows==2&&good.Issues.Any(x=>x.Code=="VOID_PAYMENT"),"Supplier void Y retained and flagged");
s=Fixture.Rows(supplier);s.Remove(supplier.DataStart+3);Check(Parse(supplier,s).Issues.Any(x=>x.Code=="FOOTER_MISSING"),"Truncated supplier missing End of Report blocked");
s=Fixture.Rows(supplier);s[supplier.DataStart+4]=new(s[supplier.DataStart]);Check(Parse(supplier,s).Issues.Any(x=>x.Code=="DATA_AFTER_FOOTER"),"Supplier data after footer not silently dropped");
// Persistence contract: control rows still classified by parser for audit but not inserted.
Check(!SqlFinanceJobProcessor.ShouldPersistRaw("SUPPLIER_PAYMENT_REGISTER","SUBTOTAL") &&
      !SqlFinanceJobProcessor.ShouldPersistRaw("SUPPLIER_PAYMENT_REGISTER","FOOTER") &&
       SqlFinanceJobProcessor.ShouldPersistRaw("SUPPLIER_PAYMENT_REGISTER","DATA") &&
       SqlFinanceJobProcessor.ShouldPersistRaw("AP_REPORT","DATA"),"Supplier controls excluded from new DB writes");
// Compact geometry fixture independent of reader's layout resolver.
var compact=supplier with {Sheet="XXAPR015___Supplier_Payment_Re_",HeaderEnd=15,DataStart=17,Width=25,
    Fields=supplier.Fields.Select(f=>f with {Column=f.Column>=8&&f.Column<=24?f.Column-1:f.Column,
        HeaderColumn=f.Column>=8&&f.Column<=24?f.Column-1:f.Column}).ToArray()};
var compactRows=Fixture.Rows(compact);
var compactHeaders=new[]{"AccountName","SupplierNum","SupplierName","SupplierSite","Alt SiteName","PaymentDate","PaymentCurr.","PaymentMethod","InvNum","Voucher Num","Invoice Date","GL Date","Invoice Amount","Payment Amount","Functional Amount","Discount Amount","Pmt doc.Num","Pmt VoucherNum","PPR","Void Status","Payee Name"};
for(var i=0;i<compact.Fields.Length;i++)compactRows[15][compact.Fields[i].HeaderColumn]=new(compactHeaders[i]);
compactRows[19]=new(){{16,new("Subtotal :")},{17,new("200.5","n")},{18,new("200.5","n")},{19,new("200.5","n")}};
var compactMonth=new FinanceParsePolicy("SELECTED_MONTH",new(2026,2,1),new(2026,3,1),false);
var compactParsed=Parse(compact,compactRows,compactMonth);
Check(compactParsed.Errors==0&&compactParsed.DataRows==2&&compactParsed.Rows.Count(r=>r.Kind=="SUBTOTAL")==1,"SPR compact physical geometry");
Check(compactParsed.Rows[0].Line?["PaymentDate"] is DateOnly day&&day==new DateOnly(2026,2,12)&&compactParsed.Rows[0].Line?["PayeeName"] is "TEST PayeeName","SPR compact field mapping");
compactRows[16]=new(){{8,new("12/02/2026")}};
Check(Parse(compact,compactRows,compactMonth).Issues.Any(i=>i.Code=="SUPPLIER_SEPARATOR_NOT_EMPTY"),"SPR data in separator cannot disappear");
compactRows.Remove(16);
compactRows[15][8]=new("Wrong Date");
Check(Parse(compact,compactRows,compactMonth).Issues.Any(i=>i.Code=="HEADER_MISMATCH"),"SPR compact wrong header rejected");
compactRows[15][8]=new("PaymentDate");
Check(Parse(compact,compactRows,new FinanceParsePolicy("SELECTED_MONTH",new(2026,1,1),new(2026,2,1),false)).Issues.Any(i=>i.Code=="WRONG_COVERAGE"),"SPR compact wrong month rejected");
compactRows[19][2]=new("unexpected supplier");
Check(Parse(compact,compactRows,compactMonth).Errors>0,"SPR malformed subtotal is not silently discarded");
// HF4.1 synthetic fixture: actual Oracle header W:X, Payee header Y,
// but Payee data in X:Y merge. Only that exact data-row geometry is supported.
{
    var rows=Fixture.Rows(compact);
    for(var i=0;i<compact.Fields.Length;i++)rows[15][compact.Fields[i].HeaderColumn]=new(compactHeaders[i]);
    rows[19]=new(){{16,new("Subtotal :")},{17,new("200.5","n")},{18,new("200.5","n")},{19,new("200.5","n")}};
    rows[17].Remove(25);rows[17][24]=new("TEST PAYEE X");
    rows[18].Remove(25);rows[18][24]=new("TEST PAYEE FORMULA","str","\"TEST PAYEE FORMULA\"");
    string[] ranges=["W15:X15","B17:C17","E17:F17","N17:O17","X17:Y17","X18:Y18"];
    ParsedFinanceFile ReadMerged(params string[] merges)
    {using var stream=Fixture.Write(compact,rows,merges);return parser.Parse(stream,"supplier.xlsx",compact.SourceCode,compactMonth,profileCode:compact.Code);}
    var parsed=ReadMerged(ranges);
    Check(parsed.Errors==0&&parsed.DataRows==2&&parsed.Rows.Count(r=>r.Line is not null)==2,"HF41 merged X:Y data accepted with original Y header");
    Check(parsed.Rows[0].Line?["PayeeName"] is "TEST PAYEE X"&&parsed.Rows[0].Line?["VoidStatus"] is "N"&&parsed.Rows[1].Line?["PayeeName"] is "TEST PAYEE FORMULA","HF41 Payee X and literal formula mapped without changing VoidStatus");
    Check(parsed.Rows[0].Cells.Any(c=>c.Ordinal==24&&c.CellReference=="X17"&&c.Text=="TEST PAYEE X"),"HF41 original raw cell address retained");
    Check(parsed.Rows.Count(r=>r.Kind=="SUBTOTAL")==1&&parsed.Rows.Count(r=>r.Kind=="FOOTER")==1&&parsed.Rows.Count(r=>SqlFinanceJobProcessor.ShouldPersistRaw("SUPPLIER_PAYMENT_REGISTER",r.Kind))==2,"HF41 controls excluded from persistence");
    Check(ReadMerged("W15:X15").Issues.Count(i=>i.Code=="UNMAPPED_CELL"&&i.Severity=="ERROR")==2,"HF41 no merge evidence rejects X data");
    Check(ReadMerged("X17:Y18").Issues.Any(i=>i.Code=="UNMAPPED_CELL"&&i.Severity=="ERROR"),"HF41 vertical/overwide merge rejected");
    Check(ReadMerged([..ranges,"W17:X17"]).Issues.Any(i=>i.Code=="UNMAPPED_CELL"&&i.RecordNumber==17),"HF41 overlapping merge rejected");
    rows[17][25]=new("COMPETING PAYEE");
    Check(ReadMerged(ranges).Issues.Any(i=>i.Code=="UNMAPPED_CELL"&&i.RecordNumber==17),"HF41 competing Y value rejected");
    rows[17].Remove(25);rows[17][3]=new("UNEXPECTED C");
    Check(ReadMerged(ranges).Issues.Any(i=>i.Code=="UNMAPPED_CELL"&&i.RecordNumber==17),"HF41 other unmapped cells still blocked");
    rows[17].Remove(3);rows[17][24]=new("WRONG CACHE","str","\"TEST PAYEE X\"");
    Check(ReadMerged(ranges).Issues.Any(i=>i.Code=="FORMULA_CACHE_MISMATCH"&&i.RecordNumber==17),"HF41 Payee X still validates formula cache");
    rows[17][24]=new("TEST PAYEE X");rows[17][8]=new("01/03/2026");
    Check(ReadMerged(ranges).Issues.Any(i=>i.Code=="WRONG_COVERAGE"&&i.RecordNumber==17),"HF41 monthly validation unchanged");
    // Manual format must not inherit the Oracle alias even when a merge is present.
    var manual=FinanceSourceProfiles.ManualInput(supplier);var manualRows=Fixture.Rows(manual);manualRows.Remove(4);manualRows.Remove(5);
    manualRows[2].Remove(25);manualRows[2][24]=new("WRONG MANUAL X");
    using(var stream=Fixture.Write(manual,manualRows,["X2:Y2"]))
        Check(parser.Parse(stream,"supplier.xlsx",manual.SourceCode,compactMonth,profileCode:manual.Code).Issues.Any(i=>i.Code=="UNMAPPED_CELL"&&i.Severity=="ERROR"),"HF41 manual template remains strict");
}
// HF42 explicit paste layouts, no shifting by guessed data values.
foreach(bool legacy in new[]{false,true})
{
    var paste=FinanceSourceProfiles.SupplierPasteInput(supplier,legacy);
    var rows=Fixture.Rows(paste);rows.Remove(4);rows.Remove(5);
    int C(string property)=>paste.Fields.Single(f=>f.Property==property).Column;
    rows[2][C("PaymentDate")]=new("6-Feb-26");rows[2][C("PayeeName")]=new("SYNTHETIC PAYEE");
    rows[4]=new(){{C("InvoiceAmount"),new("Subtotal :")},{C("PaymentAmount"),new("200.5","n")},{C("FunctionalAmount"),new("200.5","n")},{C("DiscountAmount"),new("0","n")}};
    var parsed=Parse(paste,rows,new("SELECTED_MONTH",new(2026,2,1),new(2026,3,1),false));
    Check(parsed.Errors==0&&parsed.DataRows==2&&parsed.Rows[0].Line?["PayeeName"] is "SYNTHETIC PAYEE"&&parsed.Rows[0].Line?["PaymentDate"] is DateOnly hf42PaymentDate&&hf42PaymentDate==new DateOnly(2026,2,6),$"HF42 {paste.Sheet} physical paste and Oracle text date");
    Check(parsed.Rows.Count(x=>x.Kind=="SUBTOTAL")==1&&parsed.Rows.Count(x=>SqlFinanceJobProcessor.ShouldPersistRaw("SUPPLIER_PAYMENT_REGISTER",x.Kind))==2,$"HF42 {paste.Sheet} exact subtotal excluded");
    rows[2][legacy?26:25]=new("CONFLICT");
    Check(Parse(paste,rows,new("SELECTED_MONTH",new(2026,2,1),new(2026,3,1),false)).Issues.Any(x=>x.Code=="UNMAPPED_CELL"&&x.Severity=="ERROR"),$"HF42 {paste.Sheet} competing extra cell blocked");
}

var sprRealIndex=Array.IndexOf(args,"--spr-real-file");
if(sprRealIndex>=0)
{
    using var input=File.OpenRead(args[sprRealIndex+1]);
    var actual=parser.Parse(input,"supplier.xlsx","SUPPLIER_PAYMENT_REGISTER",
        new FinanceParsePolicy("SELECTED_MONTH",new(2026,1,1),new(2026,2,1),false),profileCode:"PAYMENT_ORACLE_XXAPR015_V1");
    Console.WriteLine($"SPR data={actual.DataRows}; typed={actual.Rows.Count(r=>r.Line is not null)}; errors={actual.Errors}; warnings={actual.Warnings}; subtotal={actual.Rows.Count(r=>r.Kind=="SUBTOTAL")}; footer={actual.Rows.Count(r=>r.Kind=="FOOTER")}");
    foreach(var issue in actual.Issues.Where(i=>i.Severity=="ERROR").Take(30))Console.WriteLine($"ERROR {issue.Code} row={issue.RecordNumber} col={issue.Column}");
    Check(actual.Errors==0 && actual.DataRows==425 && actual.Rows.Count(r=>r.Line is not null)==425 && actual.Rows.Count(r=>r.Kind=="SUBTOTAL")==10 && actual.Rows.Count(r=>r.Kind=="FOOTER")==1,"SPR January real file 425 transactions / 10 subtotal / 1 footer");
    Check(actual.Rows.Count(r=>SqlFinanceJobProcessor.ShouldPersistRaw("SUPPLIER_PAYMENT_REGISTER",r.Kind))==425,"SPR persistence candidates = 425");
    Check(actual.Rows.Count(r=>r.Line?.GetValueOrDefault("PaymentCurrency") is "VND")==332 && actual.Rows.Count(r=>r.Line?.GetValueOrDefault("PaymentCurrency") is "USD")==93,"SPR currency counts");
    Check(actual.Rows.Count(r=>r.Line?.GetValueOrDefault("PaymentAmount") is decimal amount && amount<0)==12,"SPR negative payments retained");
    Console.WriteLine("SPR_REAL_FILE_CHECKS_PASS");
}
var hf4SprIndex=Array.IndexOf(args,"--hf4-spr-sample");
if(hf4SprIndex>=0)
{
    using var sample=File.OpenRead(args[hf4SprIndex+1]);
    Check(Convert.ToHexString(SHA256.HashData(sample))=="F46A270C11863BAB0E53C4EE3876C36F7EC91523179421D6B28F13E9F54E582D","HF4 SPR sample checksum");
    sample.Position=0;
    var actual=parser.Parse(sample,"supplier.xlsx","SUPPLIER_PAYMENT_REGISTER",new FinanceParsePolicy("SELECTED_MONTH",new(2026,1,1),new(2026,2,1),false),profileCode:"PAYMENT_ORACLE_XXAPR015_V1");
    Console.WriteLine($"HF4 SPR: data={actual.DataRows}; typed={actual.Rows.Count(x=>x.Line is not null)}; errors={actual.Errors}; warnings={actual.Warnings}");
    foreach(var i in actual.Issues.Where(x=>x.Severity=="ERROR"))Console.WriteLine($"ERROR {i.Code} row={i.RecordNumber} col={i.Column}");
    Check(actual.Errors==0&&actual.DataRows==4&&actual.Rows.Count(x=>x.Line is not null)==4&&actual.Rows.Count(x=>x.Kind=="SUBTOTAL")==1&&actual.Rows.Count(x=>x.Kind=="FOOTER")==1,"HF4 SPR sample: four transactions, no subtotal/footer in typed rows");
    Console.WriteLine("HF4_SPR_SAMPLE_PASS");
}
// Both payment sources retain their V1 contract and add a separately frozen V2 contract.
var newUsd=FinanceSourceProfiles.Get("EX_USD","EX_USD_WORKBOOK_V2");
var newVnd=FinanceSourceProfiles.Get("EX_VND","EX_VND_WORKBOOK_V2");
Check(newUsd.Width==7 && newUsd.HeaderStart==1 && newUsd.DataStart==2 && newUsd.Fields[3].Property=="BankReference" && newUsd.Fields[6].Property=="AfsPaymentReference", "USD V2 exact 7-column contract");
Check(newVnd.Width==6 && newVnd.Fields.Length==6 && newVnd.Fields[5].Property=="AfsPaymentReference", "VND V2 exact 6-column contract");
Check(FinanceSourceProfiles.Get("EX_USD").Code=="EX_USD_WORKBOOK_V1" && FinanceSourceProfiles.Get("EX_VND").Code=="EX_VND_WORKBOOK_V1", "Legacy Finance V1 contract retained");
var usd=FinanceSourceProfiles.Get("EX_USD");var u=Fixture.Rows(usd);u[usd.DataStart][3]=new("37029.5","n","40398-3368.5");good=Parse(usd,u);
Check(good.Errors==0&&(decimal?)good.Rows[0].Line!["InvoiceAmount"]==37029.5m&&good.Issues.Any(x=>x.Code=="FORMULA_CACHED_VALUE"),"USD amount cache allowed explicitly with warning");
Check(Parse(usd,u,policy with{AllowCachedAmountFormulas=false}).Issues.Any(x=>x.Code=="FORMULA_UNSUPPORTED"),"USD cached formula policy false rejects it");
u[usd.DataStart][3]=new("123","n","[external.xlsx]Sheet1!A1");Check(Parse(usd,u).Issues.Any(x=>x.Code=="FORMULA_UNSUPPORTED"),"External formula blocked, no evaluation");
u=Fixture.Rows(usd);u[usd.DataStart][4]=new(null);u[usd.DataStart][5]=new(null);good=Parse(usd,u);Check(good.Errors==0&&good.Issues.Any(x=>x.Code=="LINK_DATA_MISSING"),"USD optional PO/declaration missing does not fabricate values");
u=Fixture.Rows(usd);u[usd.DataStart][11]=new("Unmapped note");good=Parse(usd,u);Check(good.Errors==0&&good.Rows[0].Cells.Any(x=>x.Ordinal==11)&&good.Issues.Any(x=>x.Code=="UNMAPPED_CELL"),"USD extra K note preserved, warning required");
var vnd=FinanceSourceProfiles.Get("EX_VND");var v=Fixture.Rows(vnd);v[vnd.DataStart][5]=new("0000714/0000715");v[vnd.DataStart][8]=new("107919707931");good=Parse(vnd,v);
Check(good.Errors==0&&(string?)good.Rows[0].Line!["InvoiceReference"]=="0000714/0000715"&&good.Issues.Any(x=>x.Code=="REFERENCE_NEEDS_REVIEW"),"VND slash reference preserved, not split");
Check(good.Rows[0].Cells.Any(x=>x.Ordinal==8)&&good.Issues.Any(x=>x.Code=="UNMAPPED_CELL"),"VND extra H cell preserved");
v=Fixture.Rows(vnd);v[vnd.DataStart][2]=new("46028","n");good=Parse(vnd,v);Check(good.Errors==0&&good.Rows[0].Line!["BankDate"] is DateOnly,"Excel date serial decoded by typed column");
v[vnd.DataStart][2]=new("60","n");Check(Parse(vnd,v).Issues.Any(x=>x.Code=="INVALID_DATE"),"Excel fictitious 1900-02-29 rejected");
try{FinanceSourcePolicy.Resolve("{\"ingestionMode\":\"SNAPSHOT\"}",new(2026,9,1),new(2026,10,1));Check(false,"Missing policy");}catch(PoImportFault e){Check(e.Code=="FINANCE_PERIOD_POLICY_REQUIRED","Missing period policy fails clearly");}
try{FinanceSourceProfiles.Get("AP_REPORT]; DROP TABLE sec.AppUser");Check(false,"Unknown source");}catch(PoImportFault e){Check(e.Status==404,"Source identifiers are strictly whitelisted");}
var sampleIndex=Array.IndexOf(args,"--write-samples");
if(sampleIndex>=0)
{
 var folder=Path.GetFullPath(args[sampleIndex+1]);Directory.CreateDirectory(folder);
 foreach(var p in FinanceSourceProfiles.All)
 {
  var rows=Fixture.Rows(p);using(var stream=Fixture.Write(p,rows))using(var file=File.Create(Path.Combine(folder,p.SourceCode+"_01_valid.xlsx")))stream.CopyTo(file);
  var date=p.Fields.Single(f=>f.Property==p.CoverageProperty);rows[p.DataStart][date.Column]=new("31/02/2026");
  using(var stream=Fixture.Write(p,rows))using(var file=File.Create(Path.Combine(folder,p.SourceCode+"_02_bad_date.xlsx")))stream.CopyTo(file);
 }
 Console.WriteLine("Synthetic samples written (no real financial data).");
}
// Payment V2 regression: original and small fixtures.
var smallIndex = Array.IndexOf(args, "--payment-v2-small-dir");
var realV2Index = Array.IndexOf(args, "--payment-v2-real-dir");

if (smallIndex >= 0 && realV2Index >= 0)
{
    throw new ArgumentException(
        "Use only one Payment V2 regression mode.");
}

var v2Index = smallIndex >= 0 ? smallIndex : realV2Index;

if (v2Index >= 0)
{
    if (v2Index + 1 >= args.Length)
    {
        throw new ArgumentException(
            "Payment V2 fixture directory is required.");
    }

    var directory = Path.GetFullPath(args[v2Index + 1]);

    var expectedUsdRows = smallIndex >= 0 ? 8 : 458;

    foreach (var (profile, fileName, expected) in new[]
    {
        (newVnd, "Payment_Input_VND.xlsx", 5),
        (newUsd, "Payment_Input_USD.xlsx", expectedUsdRows)
    })
    {
        using var input = File.OpenRead(
            Path.Combine(directory, fileName));

        var parsed = parser.Parse(
            input,
            fileName,
            profile.SourceCode,
            policy,
            profileCode: profile.Code);

        var typedCount = parsed.Rows.Count(
            r => r.Line is not null);

        // Print diagnostics before assertions.
        Console.WriteLine(
            $"DIAGNOSTIC: {profile.Code} | " +
            $"Expected={expected} | " +
            $"Raw={parsed.Rows.Count} | " +
            $"Data={parsed.DataRows} | " +
            $"Typed={typedCount} | " +
            $"Errors={parsed.Errors} | " +
            $"Warnings={parsed.Warnings}");

        foreach (var issue in parsed.Issues
            .Where(x => x.Severity == "ERROR")
            .Take(10))
        {
            Console.WriteLine(
                $"{profile.Code} ERROR {issue.Code} " +
                $"row={issue.RecordNumber} " +
                $"col={issue.Column}: {issue.Message}");
        }

        Check(
            parsed.Errors == 0 &&
            parsed.DataRows == expected &&
            typedCount == expected,
            profile.Code +
            " real source row count and typed validation");

        var first = parsed.Rows
            .First(r => r.Line is not null).Line!;

        if (profile.SourceCode == "EX_VND")
        {
            Check(
                !first.ContainsKey("BankPaymentReference"),
                "VND V2 removed column stays unmapped, not fabricated");
        }
        else
        {
            Check(
                !first.ContainsKey("PoNumber") &&
                !first.ContainsKey("CustomsDeclaration"),
                "USD V2 removed columns stay unmapped, not fabricated");
        }

        Console.WriteLine(
            $"{profile.Code}: rows={parsed.DataRows}, " +
            $"errors={parsed.Errors}, warnings={parsed.Warnings}");
    }
}
var realIndex=Array.IndexOf(args,"--real-dir");
if(realIndex>=0)
{
 var folder=Path.GetFullPath(args[realIndex+1]);
 var specs=new[]{
  ("AP_REPORT","XXAPR017___Invoice_Detail_Repo_280926.xlsx","105f4fcb3350627967a3e7bc4de60c73d7d302a45b532c84806affbc2c7cbcff",2450,2450),
  ("SUPPLIER_PAYMENT_REGISTER","XXAPR015___Supplier_Payment_Re_280926.xlsx","05ba457960031b67c7c9ee9710c41ffbfc94711133befe1d5b3a5ff03403fe5c",3422,3506),
  ("EX_USD","EX_USD(1).xlsx","74f3079b1167d49396d5523e0afe9ce03432970a0633448e305a5877fb603268",538,538),
  ("EX_VND","EX_VND(1).xlsx","68ea0f95ba9f4b16adf9fac6725fc9f0298e2aa0f3767d5fe2a9016cbd45f9e4",2268,2268)
 };
 foreach(var(source,file,sha,typed,rawCount) in specs)
 {
  using var fileStream=File.OpenRead(Path.Combine(folder,file));Check(Convert.ToHexString(SHA256.HashData(fileStream)).Equals(sha,StringComparison.OrdinalIgnoreCase),source+" real SHA256");
  fileStream.Position=0;var parsed=parser.Parse(fileStream,file,source,policy);
  if(parsed.Errors>0)foreach(var issue in parsed.Issues.Where(x=>x.Severity=="ERROR").Take(8))Console.WriteLine($"ERROR {issue.Code} row={issue.RecordNumber} column={issue.Column}: {issue.Message}");
  Check(parsed.Errors==0&&parsed.DataRows==typed&&parsed.Rows.Count(x=>x.Line is not null)==typed&&parsed.Rows.Count==rawCount,source+" real row/raw/typed counts");
  if(source=="AP_REPORT")Check(parsed.Rows.Count(x=>x.Line?["InvoiceGrossAmount"] is decimal m&&m<0)==49,"AP 49 negative rows retained");
  if(source=="SUPPLIER_PAYMENT_REGISTER")Check(parsed.Rows.Count(x=>x.Line?.GetValueOrDefault("VoidStatus") is "Y")==8&&parsed.Rows.Count(x=>x.Kind=="SUBTOTAL")==83,"Supplier 8 void and 83 subtotal retained");
  if(source=="EX_USD")
  {Check((decimal?)parsed.Rows.Single(x=>x.RecordNumber==20).Line!["InvoiceAmount"]==355000m&&(decimal?)parsed.Rows.Single(x=>x.RecordNumber==202).Line!["InvoiceAmount"]==37029.5m,"USD C20/C202 cached values exact");
   Check(parsed.Rows.Single(x=>x.RecordNumber==173).Cells.Any(x=>x.CellReference=="K173"&&x.Text is not null),"USD real K173 extra note kept");}
  if(source=="EX_VND")Check(parsed.Rows.Single(x=>x.RecordNumber==398).Cells.Any(x=>x.CellReference=="H398"&&x.Text=="107919707931"),"VND real H398 extra value kept");
  Console.WriteLine($"PROFILE {source}: data={parsed.DataRows}, raw={parsed.Rows.Count}, errors={parsed.Errors}, warnings={parsed.Warnings}");
 }
}
// The supplied RA workbook spans several months. It must fail January submission,
// not be filtered into a valid snapshot. Diagnostics contain coordinates, not cell values.
var raR1Index=Array.IndexOf(args,"--r1-ra-real-file");
if(raR1Index>=0)
{
 if(args.Length!=2||raR1Index!=0)throw new ArgumentException("Usage: --r1-ra-real-file <absolute Receipt_Application.xlsx path>");
 var p=FinanceSourceProfiles.CorrectedMonthlyRa;
 using var input=File.OpenRead(args[1]);
 var actual=parser.Parse(input,"Receipt_Application.xlsx",p.SourceCode,new("SELECTED_MONTH",new(2026,1,1),new(2026,2,1),false),profileCode:p.Code);
 var typed=actual.Rows.Count(r=>r.Line is not null);
 var coverage=actual.Issues.Count(i=>i.Severity=="ERROR"&&i.Code=="WRONG_COVERAGE");
 Console.WriteLine($"RA V3 January negative test: Raw={actual.Rows.Count} Data={actual.DataRows} Typed={typed} Errors={actual.Errors} WrongCoverage={coverage} Warnings={actual.Warnings}");
 foreach(var issue in actual.Issues.Where(i=>i.Severity=="ERROR"&&i.Code!="WRONG_COVERAGE").Take(15))Console.WriteLine($"ERROR {issue.Code} row={issue.RecordNumber} column={issue.Column}");
 Check(actual.Rows.Count==22 && actual.DataRows==22 && typed==3 && coverage==19 && actual.Errors==19,"RA real multi-month workbook rejected for January, all 22 raw rows retained");
}
// M1.03.02B: parser and runtime profile. Catalog activation is a separate DEV migration.
{
 var p=FinanceSourceProfiles.PoExport;
 var month=new FinanceParsePolicy("SELECTED_MONTH",new(2026,2,1),new(2026,3,1),false);
 Dictionary<int,Dictionary<int,Cell>> ExportRows()
 {
     var rows=Fixture.Rows(p);
     rows[2][3]=new("ABCV0001 - TEST"); rows[3][3]=new("ABCX0002 - TEST");
     rows[2][18]=new(" - "); rows[2][22]=new("0","b"); rows[3][22]=new("1","b");
     rows[2][8]=new("01/03/2026"); rows[2][6]=new(null);
     return rows;
 }
 Check(p.Fields.Length==22 && p.Width==22 && p.Sheet=="EXPORT" && p.CoverageProperty=="CreatedDate","PO_EXPORT exact 22-column profile");
 Check(FinanceSourceProfiles.Get("PO_EXPORT",FinanceSourceProfiles.PoExportCode)==p,"PO_EXPORT explicit parser profile registered");
 Check(FinanceSourceProfiles.Get("PO_EXPORT")==p,"PO_EXPORT default runtime profile registered");
 Check(FinanceSourceProfiles.DownloadTemplate(p)==p,"PO_EXPORT download uses exact original EXPORT layout");
 // Test the public contract rather than accessing the internal format implementation.
 try{FinanceSourceProfiles.ManualInput(p);Check(false,"PO_EXPORT must reject manual input");}
 catch(InvalidDataException){Check(true,"PO_EXPORT rejects manual input profile");}
 foreach(var extension in new[]{".csv",".xls",".xlsm"})
     Check(Parse(p,ExportRows(),month,extension:extension).Errors>0,"PO_EXPORT rejects "+extension);
 var exportBinding="""{"requiredProfile":"PO_EXPORT_XLSX_V1_MONTHLY"}""";
 FinanceSourcePolicy.RequireMonthlyProfile(exportBinding,p,month);
 Check(true,"PO_EXPORT exact bound month policy accepted");
 foreach(var rejected in new[]{month with {PeriodMode="YEAR_TO_PERIOD"},month with {AllowCachedAmountFormulas=true},month with {EndExclusive=new DateOnly(2026,2,20)}})
 {
     try{FinanceSourcePolicy.RequireMonthlyProfile(exportBinding,p,rejected);Check(false,"PO_EXPORT invalid policy");}
     catch(PoImportFault e){Check(e.Code=="MONTHLY_PROFILE_REQUIRED","PO_EXPORT invalid binding policy rejected");}
 }
 try{FinanceSourcePolicy.RequireMonthlyProfile("{}",p,month);Check(false,"PO_EXPORT missing binding");}
 catch(PoImportFault e){Check(e.Code=="MONTHLY_PROFILE_REQUIRED","PO_EXPORT missing profile binding rejected");}
 var exportParsed=Parse(p,ExportRows(),month);
 Check(exportParsed.Errors==0 && exportParsed.DataRows==2 && exportParsed.Rows.All(r=>r.Line is not null),"PO_EXPORT typed rows: both sites, CreatedDate not IssuedDate");
 Check(FinanceSourceProfiles.ResolvePoExportSite((string?)exportParsed.Rows[0].Line!["OrderReference"])=="1000" && FinanceSourceProfiles.ResolvePoExportSite((string?)exportParsed.Rows[1].Line!["OrderReference"])=="6000","PO_EXPORT fourth character routes sites");
 Check(FinanceSourceProfiles.ResolvePoExportSite("ABCv") == "6000" && FinanceSourceProfiles.ResolvePoExportSite(" AB ")==null,"PO_EXPORT uppercase V exact, short order rejected");
 Check(exportParsed.Rows[0].Line!["NoCharge"] is false && exportParsed.Rows[1].Line!["NoCharge"] is true && exportParsed.Rows[0].Line!["Discount"] is null && exportParsed.Rows[0].Cells.Any(c=>c.Ordinal==18 && c.Text?.Trim()=="-") && exportParsed.Issues.Any(i=>i.Code=="DISCOUNT_PLACEHOLDER"),"PO_EXPORT Boolean and raw discount dash preserved");
 var rows=ExportRows(); rows[2][3]=new("ABC");
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="INVALID_SALES_ORDER_NO"),"PO_EXPORT short order fails");
 rows=ExportRows(); rows[2][3]=new(null);
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="REQUIRED"),"PO_EXPORT blank order fails");
 rows=ExportRows(); rows[2][7]=new("01/03/2026");
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="WRONG_COVERAGE"),"PO_EXPORT rejects next month");
 rows=ExportRows(); rows[2][7]=new(null);
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="REQUIRED"),"PO_EXPORT requires CreatedDate");
 rows=ExportRows(); rows[2][22]=new("maybe");
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="INVALID_BOOLEAN"),"PO_EXPORT invalid Boolean fails");
 rows=ExportRows(); rows[2][17]=new("1.25","n","1+0.25");
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="FORMULA_UNSUPPORTED"),"PO_EXPORT formulas blocked");
 rows=ExportRows(); rows[2][23]=new("extra");
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="UNMAPPED_CELL"&&i.Severity=="ERROR"),"PO_EXPORT extra data column fails");
 rows=ExportRows(); rows[1][3]=new("Wrong header");
 Check(Parse(p,rows,month).Issues.Any(i=>i.Code=="HEADER_MISMATCH"),"PO_EXPORT wrong header fails");
 rows=ExportRows(); rows[3]=new(rows[2]);
 exportParsed=Parse(p,rows,month);
 Check(exportParsed.Errors==0 && exportParsed.DataRows==2 && exportParsed.Rows.All(r=>r.Line is not null) && exportParsed.Issues.Any(i=>i.Code=="DUPLICATE_ROW"),"PO_EXPORT duplicate rows retained");
 Check(Parse(p,ExportRows(),month with {PeriodMode="YEAR_TO_PERIOD"}).Issues.Any(i=>i.Code=="PERIOD_POLICY_UNSUPPORTED"),"PO_EXPORT rejects YTD");
 Check(Parse(p,ExportRows(),month with {EndExclusive=new(2026,2,20)}).Issues.Any(i=>i.Code=="PERIOD_POLICY_UNSUPPORTED"),"PO_EXPORT rejects partial month");
 Check(Parse(p,ExportRows(),month,extension:".xlsm").Errors>0,"PO_EXPORT XLSX only");
 using(var book=Fixture.Write(p,ExportRows(),extraSheetState:"hidden"))
 {
     exportParsed=parser.Parse(book,"fixture.xlsx",p.SourceCode,month,profileCode:p.Code);
     Check(exportParsed.Errors==0 && exportParsed.DataRows==2 && exportParsed.Rows.All(r=>r.SheetName=="EXPORT"),"PO_EXPORT ignores hidden supporting worksheet");
 }
 using(var book=Fixture.Write(p,ExportRows(),extraSheetState:"visible"))
     Check(parser.Parse(book,"fixture.xlsx",p.SourceCode,month,profileCode:p.Code).Errors>0,"PO_EXPORT rejects second visible sheet");
 using(var book=Fixture.Write(p with {Sheet="WRONG"},ExportRows()))
     Check(parser.Parse(book,"fixture.xlsx",p.SourceCode,month,profileCode:p.Code).Errors>0,"PO_EXPORT wrong sheet rejected");
 var old=FinanceSourceProfiles.Get("EX_USD");
 using(var book=Fixture.Write(old,Fixture.Rows(old),extraSheetState:"hidden"))
     Check(parser.Parse(book,"fixture.xlsx",old.SourceCode,month,profileCode:old.Code).Errors>0,"Legacy Finance still rejects hidden extra sheets");
 var privateExportIndex=Array.IndexOf(args,"--po-export-sample");
 if(privateExportIndex>=0)
 {
     if(privateExportIndex+1>=args.Length)throw new ArgumentException("--po-export-sample requires the original sample path.");
     using var input=File.OpenRead(args[privateExportIndex+1]);
     var actual=parser.Parse(input,"sample.xlsx",p.SourceCode,new FinanceParsePolicy("SELECTED_MONTH",new(2026,1,1),new(2026,2,1),false),profileCode:p.Code);
     Console.WriteLine($"PO_EXPORT SAMPLE Data={actual.DataRows} Typed={actual.Rows.Count(r=>r.Line is not null)} Errors={actual.Errors} Warnings={actual.Warnings}");
     foreach(var issue in actual.Issues.Where(i=>i.Severity=="ERROR").Take(15))Console.WriteLine($"ERROR {issue.Code} row={issue.RecordNumber} column={issue.Column}");
     Check(actual.Errors==0 && actual.DataRows==1 && actual.Rows.All(r=>r.Line is not null && r.SheetName=="EXPORT"),"PO_EXPORT supplied January sample: one typed row, hidden sheets excluded");
 }
 Console.WriteLine("M10302A_PO_EXPORT_PARSER_PASS");
}
Console.WriteLine($"Completed {checks} checks. SQL/AD/Windows/concurrency integration is a separate required gate.");
return 0;
record Cell(string? Value,string Type="inlineStr",string? Formula=null,string? FormulaKind=null,string? SharedId=null,string? Range=null);
static class Fixture
{
 static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
 public static Dictionary<int,Dictionary<int,Cell>> Rows(FinanceSourceProfile p)
 {
  var rows=new Dictionary<int,Dictionary<int,Cell>>{{p.HeaderStart,p.Fields.ToDictionary(x=>x.HeaderColumn,x=>new Cell(x.Header))}};
  for(var i=0;i<2;i++)rows[p.DataStart+i]=p.Fields.ToDictionary(x=>x.Column,x=>x.Kind switch {
   FinanceFieldKind.Number=>new Cell("100.25","n"),FinanceFieldKind.Date=>new Cell("12/02/2026"),FinanceFieldKind.Currency=>new Cell("USD"),
   FinanceFieldKind.Identifier=>new Cell("000123"),_=>new Cell(x.Property=="VoidStatus"?"N":x.Property=="InvoiceStatus"?"Validated":"TEST "+x.Property)});
  if(p.SourceCode=="SUPPLIER_PAYMENT_REGISTER")
  {rows[p.DataStart+2]=new(){{17,new("Subtotal :")},{18,new("200.5","n")},{19,new("200.5","n")},{20,new("200.5","n")}};rows[p.DataStart+3]=new(){{1,new("End of Report")}};}
  return rows;
 }
 static string Label(int c){var t="";for(;c>0;c=(c-1)/26)t=(char)('A'+(c-1)%26)+t;return t;}
 public static MemoryStream Write(FinanceSourceProfile p,Dictionary<int,Dictionary<int,Cell>> rows,string[]? merges=null,string? extraSheetState=null)
 {
  var stream=new MemoryStream();using(var zip=new ZipArchive(stream,ZipArchiveMode.Create,true))
  {
   void Add(string path,string text){using var writer=new StreamWriter(zip.CreateEntry(path).Open());writer.Write(text);}
   Add("[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
   Add("_rels/.rels","<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
   var extra=extraSheetState is null?"":$"<sheet name=\"Supporting\" sheetId=\"2\" state=\"{extraSheetState}\" r:id=\"rId2\"/>";
   Add("xl/workbook.xml",$"<workbook xmlns=\"{S}\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>{extra}<sheet name=\"{p.Sheet}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
   Add("xl/_rels/workbook.xml.rels",("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>").Replace("</Relationships>",extraSheetState is null?"</Relationships>":"<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet2.xml\"/></Relationships>"));
   if(extraSheetState is not null)Add("xl/worksheets/sheet2.xml",$"<worksheet xmlns=\"{S}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>DO NOT IMPORT</t></is></c></row></sheetData></worksheet>");
   var sheet=new XElement(S+"worksheet",new XElement(S+"sheetData",rows.OrderBy(x=>x.Key).Select(row=>new XElement(S+"row",new XAttribute("r",row.Key),row.Value.OrderBy(x=>x.Key).Select(pair=>{
    var c=pair.Value;var cell=new XElement(S+"c",new XAttribute("r",Label(pair.Key)+row.Key),new XAttribute("t",c.Type));
    if(c.Formula is not null){var f=new XElement(S+"f",c.Formula);if(c.FormulaKind is not null)f.Add(new XAttribute("t",c.FormulaKind));if(c.SharedId is not null)f.Add(new XAttribute("si",c.SharedId));if(c.Range is not null)f.Add(new XAttribute("ref",c.Range));cell.Add(f);}
    if(c.Value is not null)cell.Add(c.Type=="inlineStr"?new XElement(S+"is",new XElement(S+"t",c.Value)):new XElement(S+"v",c.Value));return cell;
   })))));
   if(merges is { Length: > 0 })sheet.Add(new XElement(S+"mergeCells",new XAttribute("count",merges.Length),merges.Select(r=>new XElement(S+"mergeCell",new XAttribute("ref",r)))));
   Add("xl/worksheets/sheet1.xml",sheet.ToString(SaveOptions.DisableFormatting));
  }stream.Position=0;return stream;
 }
}
