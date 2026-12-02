using System.Text.Json;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using Microsoft.Data.SqlClient;

var count=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);count++;}
void Reject(Action action,string code,string name){try{action();}catch(PoImportFault e)when(e.Code==code){Check(true,name);return;}Check(false,name);}
var profile=PoProfile.FinanceProductLineCode;
string Definition(string p)=>JsonSerializer.Serialize(new{profile=p});
string Frozen(string p,string mode="SELECTED_MONTH",string end="2026-02-01",int maxRows=10000)=>JsonSerializer.Serialize(new{profile=p,periodMode=mode,startDate="2026-01-01",endDateExclusive=end,maxRows,templateDefinition=new{profile=p}});
var policy=JsonSerializer.Serialize(new{ingestionMode="SNAPSHOT",financePoPeriodMode="SELECTED_MONTH",requiredProfile=profile});
var f=new PoHandoffBatchFacts(1,new(2026,1,1),new(2026,2,1),"OPEN",2,71,71,"COMMITTED","DATA","SNAPSHOT",2,0,0,true,"APPROVED",Definition(profile),Frozen(profile),policy);
PoHandoffReadPolicy.Validate(f);Check(true,"current committed monthly profile");
void Bad(PoHandoffBatchFacts facts,string code,string name)=>Reject(()=>PoHandoffReadPolicy.Validate(facts),code,name);
Bad(f with{PeriodStatus="CLOSED"},"HANDOFF_PERIOD_NOT_OPEN","closed period blocked");
Bad(f with{EndExclusive=new(2026,2,2)},"HANDOFF_PERIOD_INVALID","partial month blocked");
Bad(f with{RequirementId=null,ActiveBatchId=null},"HANDOFF_PO_NOT_CONFIRMED","no requirement blocked");
Bad(f with{ActiveBatchId=null},"HANDOFF_PO_NOT_CONFIRMED","no active pointer blocked");
Bad(f with{MatchedBatchId=72},"HANDOFF_PO_BATCH_INVALID","mismatched active pointer blocked");
Bad(f with{BatchStatus="READY"},"HANDOFF_PO_BATCH_INVALID","unconfirmed batch blocked");
Bad(f with{Kind="NO_ACTIVITY"},"HANDOFF_PO_BATCH_INVALID","no activity is not handoff data");
Bad(f with{PersistedErrors=1},"HANDOFF_PO_BATCH_INVALID","persisted errors blocked");
Bad(f with{ErrorCount=1},"HANDOFF_PO_BATCH_INVALID","batch errors blocked");
Bad(f with{FrozenOptions=Frozen(PoProfile.FinanceCode)},"HANDOFF_PO_PROFILE_REQUIRED","legacy Finance profile blocked");
Bad(f with{FrozenOptions=Frozen(PoProfile.Code)},"HANDOFF_PO_PROFILE_REQUIRED","legacy flat DEV profile blocked");
Bad(f with{TemplateStatus="DRAFT"},"HANDOFF_PO_TEMPLATE_INVALID","unapproved template blocked");
Bad(f with{FrozenOptions=Frozen(profile,"YEAR_TO_PERIOD")},"HANDOFF_PO_POLICY_INVALID","cumulative policy blocked");
Bad(f with{FrozenOptions=Frozen(profile,end:"2026-03-01")},"HANDOFF_PO_POLICY_INVALID","frozen period mismatch blocked");
Bad(f with{RequirementPolicy="{}"},"HANDOFF_PO_POLICY_INVALID","unbound requirement policy blocked");
Bad(f with{FrozenOptions="{}"},"HANDOFF_PO_POLICY_INVALID","incomplete options blocked");
Bad(f with{TotalRows=0},"HANDOFF_PO_ROW_COUNT_INVALID","empty batch blocked");
Bad(f with{TotalRows=10001},"HANDOFF_PO_ROW_COUNT_INVALID","oversized batch blocked");
PoUpdateLine Row(string site="AGBS",long batch=71,DateOnly? date=null)=>new(){BatchId=batch,SourceCodeText=site,TransactionDate=date??new DateOnly(2026,1,15)};
var a=Row();var b=Row("CSS");
PoHandoffReadPolicy.ValidateRows(f,[a,b]);Check(true,"all rows and both sites accepted");
Reject(()=>PoHandoffReadPolicy.ValidateRows(f,[a]),"HANDOFF_PO_TYPED_COUNT_MISMATCH","missing typed rows blocked");
Reject(()=>PoHandoffReadPolicy.ValidateRows(f,[a,Row(date:new(2025,12,31))]),"HANDOFF_PO_ROW_OUTSIDE_BATCH_OR_MONTH","mixed month not silently filtered");
Reject(()=>PoHandoffReadPolicy.ValidateRows(f,[a,Row(batch:72)]),"HANDOFF_PO_ROW_OUTSIDE_BATCH_OR_MONTH","wrong batch blocked");
Reject(()=>PoHandoffReadPolicy.ValidateRows(f,[a,Row("UNKNOWN")]),"HANDOFF_PO_UNKNOWN_SITE","unclassified source blocked");
Check(PoHandoffReadPolicy.ExactDecimal(null)==null,"SQL NULL preserved");
Check(PoHandoffReadPolicy.ExactDecimal("0.000000000000000000")==0m,"zero preserved");
Check(PoHandoffReadPolicy.ExactDecimal("123456789012345.123450000000000000")==123456789012345.12345m,"wide SQL trailing zeros preserved exactly");
Check(PoHandoffReadPolicy.ExactDecimal("-123.456000000000000000")==-123.456m,"negative decimal preserved");
Reject(()=>PoHandoffReadPolicy.ExactDecimal("12345678901234567890.123456789012345678"),"HANDOFF_PO_DECIMAL_NOT_EXACT","silent rounding blocked");
Reject(()=>PoHandoffReadPolicy.ExactDecimal("79228162514264337593543950336"),"HANDOFF_PO_DECIMAL_NOT_EXACT","overflow blocked");
Console.WriteLine($"Completed {count} PO Handoff reader checks. Offline technical contract only.");
if(args.Length==0)return;
if(args.Length!=1||args[0]!="--inspect-test-db")throw new ArgumentException("Only --inspect-test-db is supported.");
const string connection=@"Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=FinanceLogistics_Dev_M1_Test;Integrated Security=True;Encrypt=False;Connect Timeout=10;";
await using(var sql=new SqlConnection(connection)){
 await sql.OpenAsync();await using var cmd=sql.CreateCommand();cmd.CommandText="SELECT DB_NAME();";
 if((string?)await cmd.ExecuteScalarAsync()!="FinanceLogistics_Dev_M1_Test")throw new InvalidOperationException("WRONG_DATABASE");
}
var reader=new SqlPoHandoffReader(new PoDatabase(connection));
foreach(var (id,code) in new[]{(2,"HANDOFF_PO_PROFILE_REQUIRED"),(1,"HANDOFF_PO_PROFILE_REQUIRED"),(3,"HANDOFF_PO_NOT_CONFIRMED"),(4,"HANDOFF_PO_NOT_CONFIRMED")}){
 try{await reader.ReadAsync(id);throw new Exception("Unexpected eligible PO period: "+id);}
 catch(PoImportFault e)when(e.Code==code){Console.WriteLine($"SQL NEGATIVE PASS: PeriodId={id}; {e.Code}");}
}
Console.WriteLine("R1_04_C2_1_TEST_DB_NEGATIVE_4_OF_4_PASS");
