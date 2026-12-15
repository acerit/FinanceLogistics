using System.Data;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using FinanceLogistics.Api.Contracts;
using FinanceLogistics.Api.Controllers;
using FinanceLogistics.Api.Repositories;
using FinanceLogistics.Api.Security;
using FinanceLogistics.Api.Services;
using FinanceLogistics.Api.Web;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

var count=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);count++;}
async Task Reject(Func<Task> action,string code,string name)
{
    try{await action();}catch(PoImportFault e)when(e.Code==code){Check(true,name);return;}catch(IdentityFault e)when(e.Code==code){Check(true,name);return;}
    Check(false,name);
}
var clock=new TestClock(new DateTimeOffset(2026,12,2,0,0,0,TimeSpan.Zero));
var protector=new EphemeralDataProtectionProvider();var tokens=new PoTrustedReviewToken(protector,clock);
var session=Guid.NewGuid();var digest=new string('A',64);var issued=tokens.Issue(7,session,71,digest);
if(args.Length==0)
{
    Check(tokens.Read(issued.Token,7,session,71)==issued.Ticket,"protected token roundtrip");
    await Reject(()=>Task.FromResult(tokens.Read(issued.Token,8,session,71)),"PO_RELEASE_REVIEW_INVALID","token actor binding");
    await Reject(()=>Task.FromResult(tokens.Read(issued.Token,7,Guid.NewGuid(),71)),"PO_RELEASE_REVIEW_INVALID","token session binding");
    await Reject(()=>Task.FromResult(tokens.Read(issued.Token,7,session,72)),"PO_RELEASE_REVIEW_INVALID","token batch binding");
    var tampered=issued.Token[..20]+(issued.Token[20]=='A'?'B':'A')+issued.Token[21..];
    await Reject(()=>Task.FromResult(tokens.Read(tampered,7,session,71)),"PO_RELEASE_REVIEW_INVALID","token tampering blocked");
    await Reject(()=>Task.FromResult(tokens.Read(null,7,session,71)),"PO_RELEASE_REVIEW_INVALID","missing token blocked");
    await Reject(()=>Task.FromResult(tokens.Read(new string('x',8193),7,session,71)),"PO_RELEASE_REVIEW_INVALID","oversized token blocked");
    await Reject(()=>Task.FromResult(new PoTrustedReviewToken(new EphemeralDataProtectionProvider(),clock).Read(issued.Token,7,session,71)),"PO_RELEASE_REVIEW_INVALID","wrong key blocked");
    clock.Now=issued.Ticket.ExpiresAtUtc;
    await Reject(()=>Task.FromResult(tokens.Read(issued.Token,7,session,71)),"PO_RELEASE_REVIEW_EXPIRED","expiry boundary blocked");
    clock.Now=issued.Ticket.ExpiresAtUtc.AddMinutes(-1);
    Check(PoReviewControls.Amounts([null,null])==new PoLineAmountControl(null,0,2,0),"all null amounts not zero");
    Check(PoReviewControls.Amounts([0m,null])==new PoLineAmountControl("0",1,1,0),"zero distinct from missing");
    Check(PoReviewControls.Amounts([1.2m,-0.2m,null])==new PoLineAmountControl("1",2,1,1),"exact signed sum");
    Check(PoReviewControls.Amounts([decimal.MaxValue,decimal.MaxValue]).Sum=="158456325028528675187087900670","wide sum no decimal overflow");
    Check(PoReviewControls.Amounts([decimal.MaxValue,0.0000000000000000000000000001m]).Sum=="79228162514264337593543950335.0000000000000000000000000001","wide sum no silent rounding");
    Check(PoReviewControls.Amounts([-1.000000000000000001m,1m]).Sum=="-0.000000000000000001","negative fractional sum preserved");
    var a=new PoUpdateLine{SourceCodeText="AGBS",PoCurrency="USD",ReceiptNumber="001",InvoiceNumber="I1",InvoiceAmount=2m};
    var b=new PoUpdateLine{SourceCodeText="CSS",PoCurrency="VND",ReceiptNumber="001",InvoiceNumber="I1",InvoiceAmount=3m};
    var controls=PoReviewControls.Build([a,a,b,new PoUpdateLine{SourceCodeText="AGBS",PoCurrency=null}]);
    Check(controls[0].Rows==3&&controls[1].Rows==1,"site rows isolated");
    Check(controls[0].Currencies.Single(x=>x.PoCurrency=="USD").InvoiceAmount.Sum=="4"&&controls[0].DistinctInvoiceNumberTexts==1,"duplicate lines retained not invoice totals");
    Check(controls[0].Currencies.Single(x=>x.PoCurrency is null).InvoiceAmount.Sum is null,"null currency isolated");
    Check(PoReviewControls.Build([a])[1].Rows==0&&PoReviewControls.Build([a])[1].Currencies.Count==0,"empty site shown");
    Check(typeof(PoImportsController).GetCustomAttribute<AuthorizeAttribute>()?.Policy=="FinanceBusiness","Finance route policy retained");
    var source=new SourceAccess("PO_UPDATED","FINANCE_SHARED",AccessRules.Finance,["1000","6000"],true);
    var store=Proxy.Make<IIdentityStore>((method,arguments)=>method.Name=="SourcesAsync"?Task.FromResult(new[]{source}):throw new NotSupportedException(method.Name));
    PoImportsController Controller(bool enabled,string role=AccessRules.Finance,bool sessionPresent=true,string[]? permissions=null)
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"PoRelease:Enabled",enabled.ToString()}}).Build();
        var h=new DefaultHttpContext();h.Items[CurrentUser.ItemKey]=new UserProfile("7","synthetic",null,"Synthetic",[role],["1000","6000"],permissions??["sources.confirm"]);
        if(sessionPresent)h.User=new ClaimsPrincipal(new ClaimsIdentity([new Claim("session_id",session.ToString())],"test"));
        return new PoImportsController(null!,new SqlPoControlledRelease(new PoDatabase("invalid test connection")),tokens,store,config,clock){ControllerContext=new ControllerContext{HttpContext=h}};
    }
    var disabled=Controller(false);
    await Reject(()=>disabled.ReleaseReview(71,default),"PO_RELEASE_DISABLED","review feature off before SQL");
    Check(disabled.Response.Headers.CacheControl.ToString()=="private, no-store","review no-store header");
    const string legacyJson="{\"expectedRequirementRowVersion\":\"AAAAAAAAAAA=\",\"acceptWarnings\":true}";
    var webJson=new JsonSerializerOptions(JsonSerializerDefaults.Web);
    var sharedBody=JsonSerializer.Deserialize<PoConfirmBody>(legacyJson,webJson)!;
    Check(sharedBody.ExpectedRequirementRowVersion=="AAAAAAAAAAA="&&sharedBody.AcceptWarnings,"shared non-PO confirm DTO retained");
    var legacyBody=JsonSerializer.Deserialize<PoReleaseConfirmBody>(legacyJson,webJson)!;
    if(legacyBody.ReviewToken is not null)throw new InvalidOperationException("Legacy request unexpectedly gained a review token.");
    await Reject(()=>Controller(false).Confirm(71,legacyBody,default),"PO_RELEASE_DISABLED","confirm feature off before SQL");
    await Reject(()=>Controller(true).Confirm(71,legacyBody,default),"PO_RELEASE_REVIEW_INVALID","legacy confirm body blocked before SQL");
    await Reject(()=>Controller(true,AccessRules.Logistics).ReleaseReview(71,default),"SOURCE_FORBIDDEN","Logistics blocked before SQL");
    await Reject(()=>Controller(true,AccessRules.SystemAdmin).Confirm(71,legacyBody,default),"PO_RELEASE_REVIEW_INVALID","admin reaches business validation, not bypass");
    await Reject(()=>Controller(false,AccessRules.SystemAdmin).Confirm(71,legacyBody,default),"PO_RELEASE_DISABLED","admin cannot bypass feature lock");
    await Reject(()=>Controller(true,permissions:[]).ReleaseReview(71,default),"SOURCE_FORBIDDEN","missing confirm permission blocked");
    await Reject(()=>Controller(true,sessionPresent:false).ReleaseReview(71,default),"SESSION_EXPIRED","missing session blocked");
    await Reject(()=>new SqlPoConfirmationStore().ConfirmAtomicallyAsync(new(71,7,new byte[8],true,Guid.NewGuid()),default),"PO_RELEASE_REVIEW_REQUIRED","legacy application store blocked");
    var nkStore=Proxy.Make<IIdentityStore>((method,arguments)=>method.Name=="SourcesAsync"?Task.FromResult(new[]{new SourceAccess("NK_1000","SITE_1000",AccessRules.Logistics,["1000"],true)}):throw new NotSupportedException(method.Name));
    // FT02C.2 enables the route only when explicitly configured. Offline checks must
    // exercise pre-SQL rejection; the positive release path uses a synthetic reader
    // in PoHandoffDownload.Checks (no real database or production key ring).
    PoHandoffController Handoff(bool enabled, string role, string[] sites)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {{"PoHandoff:DownloadEnabled",enabled.ToString()}}).Build();
        var controller = new PoHandoffController(nkStore,new PoDatabase("invalid test connection"),config,NullLogger<PoHandoffController>.Instance);
        var http = new DefaultHttpContext();
        http.Items[CurrentUser.ItemKey] = new UserProfile("7","synthetic",null,"Synthetic",[role],sites,["sources.read"]);
        controller.ControllerContext = new ControllerContext{HttpContext=http};
        return controller;
    }
    await Reject(()=>Handoff(false,AccessRules.Finance,["1000","6000"]).Download("NK_1000",1,default),"HANDOFF_DISABLED","download flag off blocks before SQL");
    await Reject(()=>Handoff(true,AccessRules.Finance,["1000","6000"]).Download("NK_1000",0,default),"HANDOFF_PERIOD_NOT_FOUND","enabled download rejects invalid period before SQL");
    await Reject(()=>Handoff(true,AccessRules.Logistics,["6000"]).Download("NK_1000",1,default),"SOURCE_FORBIDDEN","enabled download rejects cross-site access before SQL");
    Console.WriteLine($"Completed {count} controlled Finance review offline checks.");
    return;
}
if(args.Length!=1||args[0]!="--test-db")throw new ArgumentException("Explicit --test-db required for SQL tests.");
const string connection = @"Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=FinanceLogistics_Dev_M1_Test;Integrated Security=True;Encrypt=False;Connect Timeout=10;";
await using var c = new SqlConnection(connection);
await c.OpenAsync();
SqlCommand Cmd(string sql, SqlTransaction? tx = null, params (string Name, object? Value)[] args)
{
    var cmd = new SqlCommand(sql,c,tx) {CommandTimeout=30};
    foreach(var (name,value) in args) cmd.Parameters.AddWithValue(name,value ?? DBNull.Value);
    return cmd;
}
async Task<object?> Scalar(string sql,SqlTransaction? tx=null,params (string Name,object? Value)[] args)
{ await using var cmd=Cmd(sql,tx,args);return await cmd.ExecuteScalarAsync(); }
async Task Exec(string sql,SqlTransaction? tx=null,params (string Name,object? Value)[] args)
{ await using var cmd=Cmd(sql,tx,args);await cmd.ExecuteNonQueryAsync(); }
await Exec("""
    SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON;
    SET CONCAT_NULL_YIELDS_NULL ON; SET QUOTED_IDENTIFIER ON; SET NUMERIC_ROUNDABORT OFF;
    SET XACT_ABORT ON; SET LOCK_TIMEOUT 10000;
    IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1
        THROW 51300,'Wrong database or instance.',1;
    IF EXISTS(SELECT 1 FROM ops.ProcessingJob WHERE Status IN ('QUEUED','RUNNING')) THROW 51301,'Active jobs.',1;
    IF EXISTS(SELECT 1 FROM ingest.PoReleaseReview) OR EXISTS(SELECT 1 FROM ingest.PoSiteRelease) OR EXISTS(SELECT 1 FROM ingest.LogisticsHandoffBinding)
        THROW 51302,'Tests require empty release storage.',1;
    """);
await using(var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable))
{
    try
    {
        var start=new DateOnly(2099,12,1);
        while(Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM cfg.ReportingPeriod WHERE StartDate=@month",tx,("@month",start.ToDateTime(TimeOnly.MinValue))))!=0)
            start=start.AddMonths(-1);
        var month=start.ToString("yyyy-MM",System.Globalization.CultureInfo.InvariantCulture);
        var p=Convert.ToInt32(await Scalar("INSERT cfg.ReportingPeriod(PeriodCode,StartDate,EndDateExclusive) VALUES(@code,@start,DATEADD(month,1,@start)); SELECT SCOPE_IDENTITY();",tx,("@code",month),("@start",start.ToDateTime(TimeOnly.MinValue))));
        var profile=PoProfile.FinanceProductLineCode;
        var definition=JsonSerializer.Serialize(new{profile});
        var policy=JsonSerializer.Serialize(new{ingestionMode="SNAPSHOT",requiredProfile=profile,financePoPeriodMode="SELECTED_MONTH"});
        var options=JsonSerializer.Serialize(new{profile,periodMode="SELECTED_MONTH",startDate=start.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),endDateExclusive=start.AddMonths(1).ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),maxRows=10000,templateDefinition=new{profile}});
        var req=Convert.ToInt64(await Scalar("INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,PolicySnapshotJson) VALUES(@p,'PO_UPDATED','FINANCE_SHARED',@policy); SELECT SCOPE_IDENTITY();",tx,("@p",p),("@policy",policy)));
        var actor=Convert.ToInt64(await Scalar("INSERT sec.AppUser(WindowsSid,DisplayName) VALUES(CONCAT('CONTROLLED_TEST_',NEWID()),N'Synthetic Finance'); SELECT SCOPE_IDENTITY();",tx));
        var otherActor=Convert.ToInt64(await Scalar("INSERT sec.AppUser(WindowsSid,DisplayName) VALUES(CONCAT('CONTROLLED_TEST_',NEWID()),N'Synthetic non Finance'); SELECT SCOPE_IDENTITY();",tx));
        await Exec("INSERT sec.UserRole(UserId,RoleCode,GrantedByUserId) VALUES(@actor,'FINANCE',@actor);",tx,("@actor",actor));
        var template=Convert.ToInt64(await Scalar("""
            INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc)
            SELECT 'PO_UPDATED',COALESCE(MAX(VersionNo),0)+1,'APPROVED',@definition,@actor,SYSUTCDATETIME() FROM cfg.TemplateVersion WHERE SourceCode='PO_UPDATED';
            SELECT SCOPE_IDENTITY();
            """,tx,("@definition",definition),("@actor",actor)));
        var file=Convert.ToInt64(await Scalar("""
            INSERT ingest.StoredFile(StorageKey,OriginalName,MediaType,SizeBytes,Sha256,Purpose,CreatedByUserId)
            VALUES(CONCAT('RELEASE_CONTROLLED_TEST_',NEWID()),N'SYNTHETIC.xlsx','application/octet-stream',0,HASHBYTES('SHA2_256','fixture'),'INPUT',@actor); SELECT SCOPE_IDENTITY();
            """,tx,("@actor",actor)));
        async Task<(long Id,IReadOnlyList<PoSiteContent> Content)> Batch(int version,decimal a,decimal? b,int warnings=0)
        {
            var id=Convert.ToInt64(await Scalar("""
                INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,WarningCount,UploadedByUserId)
                VALUES(@req,'PO_UPDATED',@template,@file,@version,'DATA','READY','SNAPSHOT',@options,@rows,@warnings,@actor); SELECT SCOPE_IDENTITY();
                """,tx,("@req",req),("@template",template),("@file",file),("@version",version),("@options",options),("@rows",b is null?1:2),("@warnings",warnings),("@actor",actor)));
            var rows=new List<PoUpdateLine>();
            async Task Row(string site,decimal amount)
            {
                var raw=Convert.ToInt64(await Scalar("INSERT ingest.RawRow(BatchId,SheetName,RecordNumber,CellsJson) VALUES(@batch,N'Synthetic',@row,N'[]'); SELECT SCOPE_IDENTITY();",tx,("@batch",id),("@row",rows.Count+1)));
                await Exec("INSERT src.PoUpdateLine(BatchId,RawRowId,SourceCode,SourceCodeText,ReceiptNumber,TransactionDate,InvoiceAmount,ProductLine) VALUES(@batch,@raw,'PO_UPDATED',@site,N'0001',@date,@amount,N'0007');",tx,("@batch",id),("@raw",raw),("@site",site),("@date",start.ToDateTime(TimeOnly.MinValue)),("@amount",amount));
                rows.Add(new(){BatchId=id,SourceCodeText=site,ReceiptNumber="0001",TransactionDate=start,InvoiceAmount=amount,ProductLine="0007"});
            }
            await Row("AGBS",a);if(b is decimal amount)await Row("CSS",amount);
            await Exec("INSERT ops.ProcessingJob(JobType,IdempotencyKey,PayloadJson,Status,AvailableAtUtc,CompletedAtUtc) VALUES('PO_VALIDATE',CONCAT('po-validate:',@batch),N'{}','SUCCEEDED',SYSUTCDATETIME(),SYSUTCDATETIME());",tx,("@batch",id));
            for(var i=0;i<warnings;i++) await Exec("INSERT ingest.ImportIssue(BatchId,Severity,IssueCode,Message) VALUES(@batch,'WARNING','SYNTHETIC_WARNING',N'Original warning');",tx,("@batch",id));
            return (id,PoHandoffReconciliation.FromFinance(p,start,id,rows));
        }
        Task<PoTrustedReviewSnapshot> Preview(long id,long? user=null)=>SqlPoControlledRelease.PreviewWithinAsync(c,tx,p,req,id,user??actor);
        var ack=new PoReleaseAcknowledgement(true,true,true,null);
        var revisionAck=ack with{RevisionReason="Synthetic revision"};
        Task<PoPublishedRelease> Publish(PoTrustedReviewSnapshot snap,PoReleaseAcknowledgement? a=null,bool accept=false,DateTimeOffset? expiry=null,string? expected=null,Guid? correlation=null)
        {
            var t=tokens.Issue(actor,session,snap.Review.CandidateBatchId,SqlPoControlledRelease.Digest(snap));
            var ticket=tokens.Read(t.Token,actor,session,snap.Review.CandidateBatchId);
            return SqlPoControlledRelease.ConfirmWithinAsync(c,tx,p,req,snap.Review.CandidateBatchId,actor,expected??ticket.Digest,expiry??ticket.ExpiresAtUtc,clock,a??ack,accept,correlation??Guid.NewGuid());
        }
        async Task<long> Revision()=>Convert.ToInt64(await Scalar("SELECT DataRevision FROM cfg.ReportingPeriod WHERE PeriodId=@p",tx,("@p",p)));
        async Task<int> Reviews()=>Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.PoReleaseReview WHERE PeriodId=@p",tx,("@p",p)));
        async Task<int> Releases()=>Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.PoSiteRelease WHERE PeriodId=@p",tx,("@p",p)));
        async Task<int> Audits()=>Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ops.AuditEvent WHERE ActionCode='PO_CONTROLLED_RELEASE' AND ActorUserId=@actor",tx,("@actor",actor)));
        var initialRevision=await Revision();var first=await Batch(1,7m,9m,1);
        await Reject(()=>Preview(first.Id,otherActor),"FINANCE_REQUIRED","SQL Finance authorization enforced");
        var snap=await Preview(first.Id);
        Check(snap.Review.FirstRelease&&snap.Sites[0].Rows==1&&snap.Sites[1].Rows==1&&snap.Versions.All(x=>x.CurrentVersion==0&&x.ProposedVersion==1),"first preview exact site counts and versions");
        Check(snap.Warnings.Single()==new PoWarningControl("SYNTHETIC_WARNING",1)&&snap.WarningDigest.Length==64,"warning evidence from SQL");
        Check(SqlPoControlledRelease.Digest(snap)==SqlPoControlledRelease.Digest(await Preview(first.Id)),"stable server snapshot digest");
        await Reject(()=>Publish(snap,accept:true,expected:new string('0',64)),"PO_RELEASE_REVIEW_STALE","altered snapshot digest blocked");
        await Reject(()=>Publish(snap,accept:true,expiry:clock.GetUtcNow()),"PO_RELEASE_REVIEW_EXPIRED","expiry checked inside transaction");
        await Reject(()=>Publish(snap,ack with{ControlTotals=false},true),"PO_RELEASE_REVIEW_REQUIRED","missing acknowledgement blocked");
        await Reject(()=>Publish(snap),"WARNINGS_NOT_ACCEPTED","warning acknowledgement enforced");
        await Exec("UPDATE ingest.ImportIssue SET Message=N'Changed warning, same count' WHERE BatchId=@batch",tx,("@batch",first.Id));
        await Reject(()=>Publish(snap,accept:true),"PO_RELEASE_REVIEW_STALE","changed warning content same count blocked");
        await Exec("UPDATE ingest.ImportIssue SET Message=N'Original warning' WHERE BatchId=@batch",tx,("@batch",first.Id));
        await Exec("UPDATE src.PoUpdateLine SET InvoiceAmount=8 WHERE BatchId=@batch AND SourceCodeText='AGBS'",tx,("@batch",first.Id));
        await Reject(()=>Publish(snap,accept:true),"PO_RELEASE_REVIEW_STALE","changed typed content blocked");
        await Exec("UPDATE src.PoUpdateLine SET InvoiceAmount=7 WHERE BatchId=@batch AND SourceCodeText='AGBS'",tx,("@batch",first.Id));
        await Exec("UPDATE ops.ProcessingJob SET Status='FAILED' WHERE IdempotencyKey=CONCAT('po-validate:',@batch)",tx,("@batch",first.Id));
        await Reject(()=>Preview(first.Id),"PO_RELEASE_JOB_NOT_SUCCEEDED","server checks job state");
        await Exec("UPDATE ops.ProcessingJob SET Status='SUCCEEDED' WHERE IdempotencyKey=CONCAT('po-validate:',@batch)",tx,("@batch",first.Id));
        await Exec("UPDATE ingest.ImportIssue SET Severity='INFO' WHERE BatchId=@batch",tx,("@batch",first.Id));
        await Reject(()=>Preview(first.Id),"PO_RELEASE_WARNING_COUNT_MISMATCH","persisted warning count mismatch blocked");
        await Exec("UPDATE ingest.ImportIssue SET Severity='WARNING' WHERE BatchId=@batch",tx,("@batch",first.Id));
        Check(await Reviews()==0&&await Releases()==0&&await Audits()==0&&await Revision()==initialRevision,"rejected attempts leave publication unchanged");
        var corr=Guid.NewGuid();var one=await Publish(await Preview(first.Id),accept:true,correlation:corr);
        Check(one.Action=="FIRST_RELEASE"&&one.Sites.Count==2&&one.Sites.All(x=>x.Version==1)&&await Reviews()==1&&await Releases()==2,"atomic first release records both sites");
        Check((string?)await Scalar("SELECT Status FROM ingest.ImportBatch WHERE BatchId=@batch",tx,("@batch",first.Id))=="COMMITTED"&&Convert.ToInt64(await Scalar("SELECT ActiveBatchId FROM ingest.SubmissionRequirement WHERE RequirementId=@req",tx,("@req",req)))==first.Id&&await Revision()==initialRevision+1,"publication updates batch pointer and revision together");
        Check(await Audits()==1&&Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ops.AuditEvent WHERE CorrelationId=@corr AND ActionCode='PO_CONTROLLED_RELEASE' AND JSON_VALUE(AfterJson,'$.reviewId')=@review",tx,("@corr",corr),("@review",one.ReviewId)))==1,"publication audit contains review and correlation");
        Check(Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.PoReleaseReview WHERE CandidateBatchId=@batch AND JSON_VALUE(ControlTotalsJson,'$.Method')='PO-RAW-LINE-CONTROLS-V1' AND JSON_VALUE(ControlTotalsJson,'$.DiagnosticOnly')='true'",tx,("@batch",first.Id)))==1,"trusted diagnostic evidence persisted");
        await Reject(()=>Publish(snap,accept:true),"PO_RELEASE_CANDIDATE_INVALID","replay after publication blocked");
        var second=await Batch(2,8m,9m);var twoPreview=await Preview(second.Id);
        Check(twoPreview.Review.RequiresReason&&twoPreview.Versions[0].ProposedVersion==2&&twoPreview.Versions[1].ProposedVersion==1,"revision preview independent versions");
        await Reject(()=>Publish(twoPreview),"PO_RELEASE_REASON_REQUIRED","revision reason enforced");
        var two=await Publish(twoPreview,revisionAck);
        Check(two.Action=="REVISION"&&two.Sites[0].Version==2&&two.Sites[1].ReleaseId==one.Sites[1].ReleaseId&&await Reviews()==2&&await Releases()==3,"site-only revision preserves unaffected release");
        var third=await Batch(3,8m,9m);var three=await Publish(await Preview(third.Id));
        Check(three.Action=="NO_CHANGE"&&three.Sites.Select(x=>x.ReleaseId).SequenceEqual(two.Sites.Select(x=>x.ReleaseId))&&await Reviews()==3&&await Releases()==3&&await Audits()==3&&await Revision()==initialRevision+3,"no change advances active pointer but keeps release ids");
        var fourth=await Batch(4,10m,11m);var fourPreview=await Preview(fourth.Id);
        // Fault injection in TEST only. DDL stays inside the fixture transaction/savepoint. XACT_ABORT OFF
        // lets us inspect the partial DML then roll it all back; actual service uses ON + whole rollback.
        await Exec("SET XACT_ABORT OFF;",tx);
        tx.Save("before_site_fault");
        await Exec("ALTER TABLE ingest.PoSiteRelease WITH NOCHECK ADD CONSTRAINT CK_C4_FAST_TEST_SITE_FAIL CHECK(SiteCode<>N'6000');",tx);
        try {await Publish(fourPreview,revisionAck);Check(false,"second site insert failure injected");}
        catch(SqlException e) when(e.Number==547&&e.Message.Contains("CK_C4_FAST_TEST_SITE_FAIL",StringComparison.Ordinal)) {Check(true,"second site insert failure injected");}
        tx.Rollback("before_site_fault");
        Check(await Reviews()==3&&await Releases()==3&&await Audits()==3&&await Revision()==initialRevision+3,"rollback removes review and partial site inserts");
        tx.Save("before_audit_fault");
        await Exec("ALTER TABLE ops.AuditEvent WITH NOCHECK ADD CONSTRAINT CK_C4_FAST_TEST_AUDIT_FAIL CHECK(ActionCode<>'PO_CONTROLLED_RELEASE');",tx);
        try {await Publish(fourPreview,revisionAck);Check(false,"audit failure injected after publication DML");}
        catch(SqlException e) when(e.Number==547&&e.Message.Contains("CK_C4_FAST_TEST_AUDIT_FAIL",StringComparison.Ordinal)) {Check(true,"audit failure injected after publication DML");}
        tx.Rollback("before_audit_fault");
        Check(await Reviews()==3&&await Releases()==3&&await Audits()==3&&await Revision()==initialRevision+3&&Convert.ToInt64(await Scalar("SELECT ActiveBatchId FROM ingest.SubmissionRequirement WHERE RequirementId=@req",tx,("@req",req)))==third.Id&&(string?)await Scalar("SELECT Status FROM ingest.ImportBatch WHERE BatchId=@batch",tx,("@batch",fourth.Id))=="READY","rollback restores active pointer batch state audit and releases");
        await Exec("SET XACT_ABORT ON;",tx);
        var final=await Publish(await Preview(fourth.Id),revisionAck);
        Check(final.Sites[0].Version==3&&final.Sites[1].Version==2&&await Audits()==4,"successful retry after rolled-back failures");
        var olderPending=await Batch(5,12m,13m);var pendingReview=await Preview(olderPending.Id);
        var newerPending=await Batch(6,14m,15m);
        await Reject(()=>Preview(olderPending.Id),"PO_RELEASE_NEWER_UPLOAD_EXISTS","older READY review rejected after a new upload");
        await Reject(()=>Publish(pendingReview,revisionAck),"PO_RELEASE_NEWER_UPLOAD_EXISTS","older issued review rejected after a new upload");
        Check(await Reviews()==4&&await Releases()==5&&await Audits()==4&&await Revision()==initialRevision+4,"newer pending upload does not publish or supersede active release");
        Check((await Preview(newerPending.Id)).Review.CandidateBatchId==newerPending.Id,"newest candidate remains reviewable");
        try{await SqlPoControlledRelease.PreviewWithinAsync(c,tx,p,req,fourth.Id,actor,new CancellationToken(true));Check(false,"cancelled review blocked");}catch(OperationCanceledException){Check(true,"cancelled review blocked");}
    }
    finally {await tx.RollbackAsync();}
}
Check(Convert.ToInt32(await Scalar("SELECT (SELECT COUNT(*) FROM ingest.PoReleaseReview)+(SELECT COUNT(*) FROM ingest.PoSiteRelease)+(SELECT COUNT(*) FROM ingest.LogisticsHandoffBinding)"))==0,"no persisted release fixtures");
Check(Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM sys.check_constraints WHERE name IN ('CK_C4_FAST_TEST_SITE_FAIL','CK_C4_FAST_TEST_AUDIT_FAIL')"))==0,"no persisted fault injection constraints");
Console.WriteLine($"Completed {count} controlled Finance release SQL checks. All synthetic DML and fault-injection DDL rolled back.");
public sealed class TestClock(DateTimeOffset now):TimeProvider {public DateTimeOffset Now{get;set;}=now;public override DateTimeOffset GetUtcNow()=>Now;}
public class Proxy:DispatchProxy
{
    public Func<MethodInfo,object?[]?,object?> Handler=null!;
    protected override object? Invoke(MethodInfo? m,object?[]? a)=>Handler(m!,a);
    public static T Make<T>(Func<MethodInfo,object?[]?,object?> handler) where T:class {var p=Create<T,Proxy>();((Proxy)(object)p).Handler=handler;return p;}
}
