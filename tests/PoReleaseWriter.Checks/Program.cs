using System.Data;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using Microsoft.Data.SqlClient;

if (args.Length != 1 || args[0] != "--test-db") throw new ArgumentException("Explicit --test-db required.");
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
var count=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);count++;}
async Task Reject(Func<Task> action,string code,string name){try{await action();}catch(PoImportFault e)when(e.Code==code){Check(true,name);return;}Check(false,name);}
await using(var weak=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.ReadCommitted)){
    try{await SqlPoReleaseWriter.PreviewAsync(c,weak,1,1,1,1);Check(false,"weak transaction blocked");}
    catch(InvalidOperationException){Check(true,"weak transaction blocked");}
    await weak.RollbackAsync();
}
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
        var actor=Convert.ToInt64(await Scalar("INSERT sec.AppUser(WindowsSid,DisplayName) VALUES(CONCAT('WRITER_TEST_',NEWID()),N'Synthetic Finance'); SELECT SCOPE_IDENTITY();",tx));
        var otherActor=Convert.ToInt64(await Scalar("INSERT sec.AppUser(WindowsSid,DisplayName) VALUES(CONCAT('WRITER_TEST_',NEWID()),N'Synthetic non Finance'); SELECT SCOPE_IDENTITY();",tx));
        await Exec("INSERT sec.UserRole(UserId,RoleCode,GrantedByUserId) VALUES(@actor,'FINANCE',@actor);",tx,("@actor",actor));
        var template=Convert.ToInt64(await Scalar("""
            INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc)
            SELECT 'PO_UPDATED',COALESCE(MAX(VersionNo),0)+1,'APPROVED',@definition,@actor,SYSUTCDATETIME() FROM cfg.TemplateVersion WHERE SourceCode='PO_UPDATED';
            SELECT SCOPE_IDENTITY();
            """,tx,("@definition",definition),("@actor",actor)));
        var file=Convert.ToInt64(await Scalar("""
            INSERT ingest.StoredFile(StorageKey,OriginalName,MediaType,SizeBytes,Sha256,Purpose,CreatedByUserId)
            VALUES(CONCAT('RELEASE_WRITER_TEST_',NEWID()),N'SYNTHETIC.xlsx','application/octet-stream',0,HASHBYTES('SHA2_256','fixture'),'INPUT',@actor); SELECT SCOPE_IDENTITY();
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
            return (id,PoHandoffReconciliation.FromFinance(p,start,id,rows));
        }
        Task<PoReleaseReview> Preview(long id,long? user=null)=>SqlPoReleaseWriter.PreviewAsync(c,tx,p,req,id,user??actor);
        var ack=new PoReleaseAcknowledgement(true,true,true,null);
        var revisionAck=ack with {RevisionReason="  Synthetic correction  "};
        const string totals="{\"syntheticOnly\":true,\"method\":\"fixture-not-business-approved\"}";
        Task<PoReleaseWriteResult> Write(PoReleaseReview review,PoReleaseAcknowledgement? a=null,bool accept=false,string evidence=totals,long? user=null)
            =>SqlPoReleaseWriter.WriteAsync(c,tx,p,req,review.CandidateBatchId,user??actor,review,a??ack,accept,evidence);
        Task<PoReleaseStorageSnapshot> Read()=>SqlPoReleaseRepository.ReadCurrentAsync(c,tx,p,req);
        async Task Promote(long id)
        {
            // Test caller ONLY: later production Confirm integration must do this and audit atomically.
            await Exec("UPDATE ingest.ImportBatch SET Status='COMMITTED',CommittedByUserId=@actor,CommittedAtUtc=SYSUTCDATETIME() WHERE BatchId=@batch AND Status='READY'; UPDATE ingest.SubmissionRequirement SET ActiveBatchId=@batch WHERE RequirementId=@req;",tx,("@actor",actor),("@batch",id),("@req",req));
        }
        var first=await Batch(1,7m,9m,1);
        await Reject(()=>Preview(first.Id,otherActor),"FINANCE_REQUIRED","non Finance actor blocked");
        var preview=await Preview(first.Id);
        Check(preview.FirstRelease&&preview.Site1000.ProposedRows==1&&preview.Site6000.ProposedRows==1,"first release preview from SQL");
        await Reject(()=>Write(preview,ack with {ControlTotals=false},true),"PO_RELEASE_REVIEW_REQUIRED","missing acknowledgement blocked");
        await Reject(()=>Write(preview),"WARNINGS_NOT_ACCEPTED","warning acceptance required");
        await Reject(()=>Write(preview,accept:true,evidence:"{}"),"PO_RELEASE_TOTALS_EVIDENCE_INVALID","empty control evidence blocked");
        await Reject(()=>Write(preview,accept:true,evidence:"invalid"),"PO_RELEASE_TOTALS_EVIDENCE_INVALID","invalid control evidence blocked");
        await Exec("UPDATE ingest.SubmissionRequirement SET ActiveBatchId=ActiveBatchId WHERE RequirementId=@req;",tx,("@req",req));
        await Reject(()=>Write(preview,accept:true),"PO_RELEASE_REVIEW_STALE","stale requirement rowversion blocked");
        preview=await Preview(first.Id);
        await Exec("UPDATE ingest.ImportBatch SET WarningCount=WarningCount WHERE BatchId=@batch;",tx,("@batch",first.Id));
        await Reject(()=>Write(preview,accept:true),"PO_RELEASE_REVIEW_STALE","stale candidate rowversion blocked");
        preview=await Preview(first.Id);
        await Exec("UPDATE src.PoUpdateLine SET InvoiceAmount=8 WHERE BatchId=@batch AND SourceCodeText='AGBS';",tx,("@batch",first.Id));
        await Reject(()=>Write(preview,accept:true),"PO_RELEASE_REVIEW_STALE","typed content changed without rowversion blocked");
        await Exec("UPDATE src.PoUpdateLine SET InvoiceAmount=7 WHERE BatchId=@batch AND SourceCodeText='AGBS';",tx,("@batch",first.Id));
        Check(Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.PoReleaseReview WHERE PeriodId=@p",tx,("@p",p)))==0,"rejected requests did not insert review");
        var one=await Write(preview,accept:true);
        Check(one.Action=="FIRST_RELEASE"&&one.Sites.Count==2&&one.Sites.All(x=>x.SiteVersion==1&&x.SourceBatchId==first.Id),"first release inserts both sites");
        Check((await Scalar("SELECT ActiveBatchId FROM ingest.SubmissionRequirement WHERE RequirementId=@req",tx,("@req",req))) is DBNull && (string?)await Scalar("SELECT Status FROM ingest.ImportBatch WHERE BatchId=@batch",tx,("@batch",first.Id))=="READY","writer does not publish or commit candidate");
        Check(Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.PoReleaseReview WHERE ReviewId=@id AND ActorUserId=@actor AND WarningCount=1 AND WarningsAccepted=1 AND ControlTotalsJson=@totals AND ISJSON(ReviewSnapshotJson)=1",tx,("@id",one.ReviewId),("@actor",actor),("@totals",totals)))==1,"final review evidence persisted");
        await Reject(()=>Write(preview,accept:true),"PO_RELEASE_HISTORY_INVALID","pending review cannot be written twice before publication");
        await Promote(first.Id);
        var verified=await Read();Check(verified.Sites.Select(x=>x.ReleaseId).SequenceEqual(one.Sites.Select(x=>x.ReleaseId)),"reader verifies first published fixture");
        await Reject(()=>Write(preview,accept:true),"PO_RELEASE_CANDIDATE_INVALID","committed candidate cannot release twice");
        var second=await Batch(2,8m,9m);var review2=await Preview(second.Id);
        await Reject(()=>Write(review2),"PO_RELEASE_REASON_REQUIRED","revision reason required");
        var two=await Write(review2,revisionAck);await Promote(second.Id);
        Check(two.Action=="REVISION"&&two.Sites[0].SiteVersion==2&&two.Sites[1].ReleaseId==one.Sites[1].ReleaseId&&(string?)await Scalar("SELECT RevisionReason FROM ingest.PoReleaseReview WHERE ReviewId=@id",tx,("@id",two.ReviewId))=="Synthetic correction","AGBS revision keeps CSS release and trims reason");
        var third=await Batch(3,8m,10m);var three=await Write(await Preview(third.Id),revisionAck);await Promote(third.Id);
        Check(three.Sites[0].ReleaseId==two.Sites[0].ReleaseId&&three.Sites[1].SiteVersion==2,"CSS revision keeps AGBS release");
        var fourth=await Batch(4,7m,9m);var four=await Write(await Preview(fourth.Id),revisionAck);await Promote(fourth.Id);
        Check(four.Sites.All(x=>x.SiteVersion==3)&&four.Sites[0].ReleaseId!=one.Sites[0].ReleaseId&&four.Sites[1].ReleaseId!=one.Sites[1].ReleaseId,"both sites revert content with new release identities");
        var fifth=await Batch(5,7m,9m);var five=await Write(await Preview(fifth.Id));await Promote(fifth.Id);
        Check(five.Action=="NO_CHANGE"&&five.Sites.Select(x=>x.ReleaseId).SequenceEqual(four.Sites.Select(x=>x.ReleaseId))&&Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.PoSiteRelease WHERE ReviewId=@id",tx,("@id",five.ReviewId)))==0,"no change writes review only");
        var sixth=await Batch(6,7m,null);var six=await Write(await Preview(sixth.Id),revisionAck);await Promote(sixth.Id);
        Check(six.Sites[0].ReleaseId==five.Sites[0].ReleaseId&&six.Sites[1].SiteVersion==4&&six.Sites[1].Content.RowCount==0,"empty site revision recorded");
        var read=await Read();Check(read.ActiveBatchId==sixth.Id&&read.Sites.Select(x=>x.ReleaseId).SequenceEqual(six.Sites.Select(x=>x.ReleaseId)),"reader verifies latest written release state");
        var seventh=await Batch(7,8m,10m);var seventhReview=await Preview(seventh.Id);
        tx.Save("before_writer");
        var transient=await Write(seventhReview,revisionAck);
        Check(transient.Sites.All(x=>x.SourceBatchId==seventh.Id),"writer participates in caller savepoint transaction");
        tx.Rollback("before_writer");
        Check((await Read()).Sites.Select(x=>x.ReleaseId).SequenceEqual(six.Sites.Select(x=>x.ReleaseId))&&Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.PoReleaseReview WHERE CandidateBatchId=@batch",tx,("@batch",seventh.Id)))==0,"caller rollback removes written review and releases");
        try{await SqlPoReleaseWriter.WriteAsync(c,tx,p,req,seventh.Id,actor,seventhReview,revisionAck,false,totals,new CancellationToken(true));Check(false,"cancellation honored");}catch(OperationCanceledException){Check(true,"cancellation honored");}
    }
    finally{await tx.RollbackAsync();}
}
Check(Convert.ToInt32(await Scalar("SELECT (SELECT COUNT(*) FROM ingest.PoReleaseReview)+(SELECT COUNT(*) FROM ingest.PoSiteRelease)+(SELECT COUNT(*) FROM ingest.LogisticsHandoffBinding);"))==0,"no persisted release fixtures");
Console.WriteLine($"Completed {count} PO release writer SQL checks. All synthetic DML rolled back; caller owns publication.");
