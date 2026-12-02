using System.Globalization;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using FinanceLogistics.Infrastructure.LogisticsNk;

var count=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);count++;}
void Reject(Action action,string name){try{action();}catch(InvalidDataException){Check(true,name);return;}Check(false,name);}
var start=new DateOnly(2026,1,1);
PoUpdateLine Row(string site="AGBS",long batch=71)=>new(){BatchId=batch,SourceCodeText=site,ReceiptNumber="000001",TransactionDate=new(2026,1,5),PoNumber="00009",ReceiptQuantity=0m,PoUnitPrice=123456789012345.12345m,PoLineReference="01",PoCurrency="USD",PoRateDate=new(2025,12,31),PoRate=25000m,ReceiptRate=25001m,ReceiptRateDate=new(2026,1,4),PurchaseFunctionalAmount=-123.456m,InvoiceNumber="=0000123",InvoiceFunctionalAmount=0m,InvoiceAmount=12.34m,LineDescription="Synthetic & <test>",ProductLine="0007"};
IReadOnlyList<PoSiteContent> Build(params PoUpdateLine[] rows)=>PoHandoffReconciliation.FromFinance(13,start,71,rows);
bool Same(PoSiteContent x,PoSiteContent y){var equal=PoHandoffReconciliation.Compare(x,y).Equal;if(equal!=(x.Fingerprint==y.Fingerprint))throw new Exception("Fingerprint and exact comparison disagree.");return equal;}
var a=Row();var b=Row("CSS");var baseline=Build(a,b,a);
Check(baseline.Count==2&&baseline[0].RowCount==2&&baseline[1].RowCount==1&&baseline.All(x=>x.Fingerprint.Length==64),"two isolated site contents");
var reordered=Build(b,a,a);Check(Same(baseline[0],reordered[0])&&Same(baseline[1],reordered[1]),"row ordering is irrelevant");
var revised=PoHandoffReconciliation.FromFinance(13,start,72,[Row("CSS",72),Row("AGBS",72),Row("AGBS",72)]);
Check(Same(baseline[0],revised[0])&&Same(baseline[1],revised[1]),"identical content across source batches");
var metadata=Row();metadata.SourceLineId=555;metadata.RawRowId=999;Check(Same(Build(a)[0],Build(metadata)[0]),"technical row identifiers ignored");
var changed=Row();changed.InvoiceAmount+=1m;var site1=Build(changed,b,a);Check(!Same(baseline[0],site1[0])&&Same(baseline[1],site1[1]),"AGBS revision impacts only 1000");
Check(Same(Build(a,changed)[0],Build(changed,a)[0]),"distinct rows reordered within same site");
var mutable=Row();var frozen=Build(mutable)[0];mutable.ProductLine="new";Check(Same(frozen,Build(a)[0]),"snapshot independent of mutable input");
Check(Build(a)[0].Fingerprint=="D168FAE6D26F1F6BC50E59A837E4216D0D8BE74C3C71BBA00419861AA4443902","canonical SHA256 golden vector");
var changedB=Row("CSS");changedB.InvoiceAmount+=1m;var site6=Build(a,changedB,a);Check(Same(baseline[0],site6[0])&&!Same(baseline[1],site6[1]),"CSS revision impacts only 6000");
var both=Build(changed,changedB,a);Check(!Same(baseline[0],both[0])&&!Same(baseline[1],both[1]),"both site revisions detected");
var removed=Build(a,b);var diff=PoHandoffReconciliation.Compare(baseline[0],removed[0]);Check(diff.MatchedRows==1&&diff.MissingRows==1&&diff.ExtraRows==0,"duplicate removal counted");
diff=PoHandoffReconciliation.Compare(removed[0],baseline[0]);Check(diff.MatchedRows==1&&diff.MissingRows==0&&diff.ExtraRows==1,"duplicate addition counted");
diff=PoHandoffReconciliation.Compare(baseline[0],site1[0]);Check(diff.MatchedRows==1&&diff.MissingRows==1&&diff.ExtraRows==1,"changed row is unmatched not guessed as a modification");
var empty=Build(b);Check(empty[0].RowCount==0&&!Same(baseline[0],empty[0])&&Same(baseline[1],empty[1]),"site becoming empty changes only that site");
Check(Same(Build(a)[1],Build(changed)[1]),"unchanged empty site fingerprint");
Check(!Same(Build(a)[1],Build(a,b)[1]),"new nonempty site revision detected");
var moved=Row("CSS");var migration=Build(moved,b,a);Check(!Same(baseline[0],migration[0])&&!Same(baseline[1],migration[1]),"site move impacts both sites");
// Verify that each of the 18 fields is included. Source casing is intentionally exact content,
// although classification is case insensitive. Changing representation may conservatively trigger review.
foreach(var name in PoProfile.PropertiesFor(PoProfile.FinanceProductLineCode)){
 var row=Row();var prop=typeof(PoUpdateLine).GetProperty(name)!;var value=prop.GetValue(row);
 prop.SetValue(row,value switch{string s when name=="SourceCodeText"=>s.ToLowerInvariant(),string s=>s+"X",decimal d=>d+1m,DateOnly d=>d.AddDays(1),_=>throw new Exception("Unexpected test field")});
 Check(!Same(Build(a)[0],Build(row)[0]),"detect Finance field "+name);
}
var n=Row();n.ProductLine=null;var e=Row();e.ProductLine="";Check(!Same(Build(n)[0],Build(e)[0]),"null distinct from empty string");
var z=Row();z.ReceiptQuantity=null;Check(!Same(Build(a)[0],Build(z)[0]),"null distinct from zero");
var scale=Row();scale.InvoiceAmount=12.3400m;Check(Same(Build(a)[0],Build(scale)[0]),"equal decimals independent of scale");
var leading=Row();leading.ReceiptNumber="1";Check(!Same(Build(a)[0],Build(leading)[0]),"leading zeros preserved");
var x=Row();x.ReceiptNumber="a|b";x.PoNumber="c";var y=Row();y.ReceiptNumber="a";y.PoNumber="b|c";Check(!Same(Build(x)[0],Build(y)[0]),"delimiter ambiguity prevented");
var originalCulture=CultureInfo.CurrentCulture;try{CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("vi-VN");Check(Same(baseline[0],Build(a,b,a)[0]),"culture invariant fingerprint");}finally{CultureInfo.CurrentCulture=originalCulture;}
Reject(()=>Build(),"empty Finance batch blocked");
Reject(()=>Build(Row("OTHER")),"unknown source blocked");
Reject(()=>Build(Row(batch:72)),"wrong batch blocked");
var wrongSource=Row();wrongSource.SourceCode="NK_1000";Reject(()=>Build(wrongSource),"wrong source blocked");
var late=Row();late.TransactionDate=start.AddMonths(1);Reject(()=>Build(late),"outside month blocked");
var undated=Row();undated.TransactionDate=null;Reject(()=>Build(undated),"missing date blocked");
Reject(()=>PoHandoffReconciliation.FromFinance(13,start.AddDays(1),71,[a]),"partial month blocked");
Reject(()=>PoHandoffReconciliation.FromFinance(13,start,71,Enumerable.Repeat(a,PoProfile.MaxRows+1).ToArray()),"row limit blocked");
Reject(()=>PoHandoffReconciliation.Compare(baseline[0],baseline[1]),"cross site comparison blocked");
var otherPeriod=PoHandoffReconciliation.FromFinance(14,start,71,[a]);Reject(()=>PoHandoffReconciliation.Compare(Build(a)[0],otherPeriod[0]),"different period identity blocked");
Check(Build(a)[0].Fingerprint!=otherPeriod[0].Fingerprint,"period bound fingerprint");
var invalidText=Row();invalidText.ProductLine="\uD800";Reject(()=>Build(invalidText),"invalid unicode blocked");
var token=new CancellationToken(true);try{PoHandoffReconciliation.FromFinance(13,start,71,[a],token);Check(false,"cancellation honored");}catch(OperationCanceledException){Check(true,"cancellation honored");}
// Use real generator/parser, with synthetic rows, not hand-written fake normalized values.
var generated=PoHandoffGenerator.Generate(13,71,start,[a,b,a]);
ParsedNkFile Parse(PoHandoffFile f){using var input=new MemoryStream(f.Content!);return new NkFileParser().Parse(input,f.FileName,"NK_"+f.SiteCode,new("SELECTED_MONTH",start,start.AddMonths(1),true,NkSourceProfiles.MaxRows,f.SiteCode=="1000"?"WARNING":null),profileCode:f.Profile);}
PoSiteContent Nk(PoHandoffFile f,ParsedNkFile p)=>PoHandoffReconciliation.FromLogistics(13,start,"NK_"+f.SiteCode,f.Profile,p);
foreach(var f in generated.Sites){var p=Parse(f);var expected=baseline.Single(s=>s.SiteCode==f.SiteCode);Check(p.Errors==0&&Same(expected,Nk(f,p)),"generator NK parser exact roundtrip "+f.SiteCode);}
var distinct=PoHandoffGenerator.Generate(13,71,start,[a,changed]).Sites[0];var distinctParsed=Parse(distinct);distinctParsed.Rows.Reverse();Check(Same(Build(a,changed)[0],Nk(distinct,distinctParsed)),"distinct parsed rows reorder within site");
var f1=generated.Sites[0];var nk=Parse(f1);nk.Rows[0].Line!["AwbBlNumber"]="LOGISTICS-ONLY";Check(Same(baseline[0],Nk(f1,nk)),"Logistics-only values excluded");
nk.Rows.Reverse();Check(Same(baseline[0],Nk(f1,nk)),"Logistics row order irrelevant");
nk.Rows[0].Line!["InvoiceAmount"]=999m;Check(!Same(baseline[0],Nk(f1,nk)),"Logistics Finance edit detected");
var bad=Parse(f1);bad.Rows[0].Line!.Remove("ProductLine");Reject(()=>Nk(f1,bad),"missing typed Finance field blocked");
bad=Parse(f1);bad.Rows[0].Line!["InvoiceAmount"]="12.34";Reject(()=>Nk(f1,bad),"wrong typed value blocked");
bad=Parse(f1);bad.Rows[0].Line!["SourceCodeText"]="CSS";Reject(()=>Nk(f1,bad),"foreign site row blocked");
bad=Parse(f1);bad.Rows[0].Line!["TransactionDate"]=start.AddMonths(1);Reject(()=>Nk(f1,bad),"foreign month row blocked");
bad=Parse(f1);bad.Rows[0]=bad.Rows[0] with {Line=null};Reject(()=>Nk(f1,bad),"unnormalized row blocked");
bad=Parse(f1);bad.Issues.Add(new("ERROR","TEST_ERROR",null,"synthetic"));Reject(()=>Nk(f1,bad),"parsed errors block reconciliation");
Reject(()=>Nk(f1,new ParsedNkFile()),"empty Logistics workbook blocked");
Reject(()=>PoHandoffReconciliation.FromLogistics(13,start,"NK_1000",NkSourceProfiles.R1Site6000Code,Parse(f1)),"wrong profile blocked");
Console.WriteLine($"Completed {count} PO Handoff reconciliation checks. Pure content comparison; no release authorization or SQL writes.");
