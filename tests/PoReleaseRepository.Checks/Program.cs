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
    try{await SqlPoReleaseRepository.ReadCurrentAsync(c,weak,1,1);Check(false,"weak transaction blocked");}
    catch(InvalidOperationException){Check(true,"weak transaction blocked");}
    await weak.RollbackAsync();
}
await using(var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable))
{
    try
    {
        await Reject(()=>SqlPoReleaseRepository.ReadCurrentAsync(c,tx,2,2),"PO_RELEASE_BOOTSTRAP_REQUIRED","legacy July active PO blocked");
        await Reject(()=>SqlPoReleaseRepository.ReadCurrentAsync(c,tx,1,1),"PO_RELEASE_BOOTSTRAP_REQUIRED","legacy October active PO blocked");
        await Reject(()=>SqlPoReleaseRepository.ReadCurrentAsync(c,tx,1,2),"REQUIREMENT_CHANGED","wrong period requirement blocked");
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
        var actor=Convert.ToInt64(await Scalar("SELECT MIN(UserId) FROM sec.AppUser WHERE IsActive=1",tx));
        if(actor<=0)throw new InvalidOperationException("Fixture actor missing.");
        var template=Convert.ToInt64(await Scalar("""
            INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc)
            SELECT 'PO_UPDATED',COALESCE(MAX(VersionNo),0)+1,'APPROVED',@definition,@actor,SYSUTCDATETIME() FROM cfg.TemplateVersion WHERE SourceCode='PO_UPDATED';
            SELECT SCOPE_IDENTITY();
            """,tx,("@definition",definition),("@actor",actor)));
        var file=Convert.ToInt64(await Scalar("""
            INSERT ingest.StoredFile(StorageKey,OriginalName,MediaType,SizeBytes,Sha256,Purpose,CreatedByUserId)
            VALUES(CONCAT('RELEASE_READER_TEST_',NEWID()),N'SYNTHETIC.xlsx','application/octet-stream',0,HASHBYTES('SHA2_256','fixture'),'INPUT',@actor); SELECT SCOPE_IDENTITY();
            """,tx,("@actor",actor)));
        Task<PoReleaseStorageSnapshot> Read()=>SqlPoReleaseRepository.ReadCurrentAsync(c,tx,p,req);
        var empty=await Read();Check(empty.ActiveBatchId is null&&empty.Sites.Count==0,"empty requirement has no release history");
        Task<PoReleasedWorkbook> Download(string site)=>SqlPoReleasedDownload.ReadWithinAsync(c,tx,site,p);
        await Reject(()=>Download("1000"),"HANDOFF_PO_NOT_CONFIRMED","download requires published release");
        async Task<(long Id,IReadOnlyList<PoSiteContent> Content)> Batch(int version,decimal a,decimal? b)
        {
            var id=Convert.ToInt64(await Scalar("""
                INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,UploadedByUserId,CommittedByUserId,CommittedAtUtc)
                VALUES(@req,'PO_UPDATED',@template,@file,@version,'DATA','COMMITTED','SNAPSHOT',@options,@rows,@actor,@actor,SYSUTCDATETIME()); SELECT SCOPE_IDENTITY();
                """,tx,("@req",req),("@template",template),("@file",file),("@version",version),("@options",options),("@rows",b is null?1:2),("@actor",actor)));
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
        Task Active(long id)=>Exec("UPDATE ingest.SubmissionRequirement SET ActiveBatchId=@batch WHERE RequirementId=@req;",tx,("@batch",id),("@req",req));
        async Task<long> Review(long batch,long? previous,string action)=>Convert.ToInt64(await Scalar("""
            INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc)
            VALUES(@req,@p,'PO_UPDATED','FINANCE_SHARED',@batch,@prev,@actor,0x0000000000000001,0x0000000000000001,@action,1,1,1,0,0,CASE WHEN @action='REVISION' THEN N'Synthetic correction' ELSE NULL END,N'{}',N'{}',SYSUTCDATETIME()); SELECT SCOPE_IDENTITY();
            """,tx,("@req",req),("@p",p),("@batch",batch),("@prev",previous),("@actor",actor),("@action",action)));
        async Task<long> Release(long review,long batch,PoSiteContent content,int version,long? previous)=>Convert.ToInt64(await Scalar("""
            INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc)
            VALUES(@review,@p,@batch,CASE WHEN @version=1 THEN 'FIRST_RELEASE' ELSE 'REVISION' END,@site,@version,@prev,CASE WHEN @version=1 THEN NULL ELSE @version-1 END,@profile,@fingerprintVersion,@hash,@rows,SYSUTCDATETIME()); SELECT SCOPE_IDENTITY();
            """,tx,("@review",review),("@p",p),("@batch",batch),("@site",content.SiteCode),("@version",version),("@prev",previous),("@profile",content.Profile),("@fingerprintVersion",PoHandoffReconciliation.FingerprintVersion),("@hash",Convert.FromHexString(content.Fingerprint)),("@rows",content.RowCount)));
        var first=await Batch(1,123456789012345.12345m,9m);await Active(first.Id);
        await Reject(()=>Read(),"PO_RELEASE_BOOTSTRAP_REQUIRED","active without release review blocked");
        await Reject(()=>Download("1000"),"PO_RELEASE_BOOTSTRAP_REQUIRED","download blocks legacy active PO");
        var r1=await Review(first.Id,null,"FIRST_RELEASE");var a1=await Release(r1,first.Id,first.Content[0],1,null);
        await Reject(()=>Read(),"PO_RELEASE_HISTORY_INVALID","partial site history blocked");
        var b1=await Release(r1,first.Id,first.Content[1],1,null);
        var initial=await Read();Check(initial.ActiveBatchId==first.Id&&initial.Sites.Count==2&&initial.Sites[0].ReleaseId==a1&&initial.Sites[1].ReleaseId==b1&&initial.Sites[0].Content.Fingerprint==first.Content[0].Fingerprint,"first release exact SQL content both sites");
        var downloadA=await Download("1000");var downloadB=await Download("6000");
        Check(downloadA.Identity.ReleaseId==a1&&downloadB.Identity.ReleaseId==b1&&downloadA.Identity.Fingerprint==first.Content[0].Fingerprint&&downloadB.Identity.Fingerprint==first.Content[1].Fingerprint&&downloadA.File.RowCount==1&&downloadB.File.RowCount==1,"download reads two independent released partitions");
        await Exec("UPDATE src.PoUpdateLine SET ProductLine=N'changed' WHERE BatchId=@batch AND SourceCodeText=N'AGBS';",tx,("@batch",first.Id));
        await Reject(()=>Read(),"PO_RELEASE_STORED_CONTENT_MISMATCH","source typed content tamper detected");
        await Reject(()=>Download("6000"),"PO_RELEASE_STORED_CONTENT_MISMATCH","download fails closed on release corruption");
        await Exec("UPDATE src.PoUpdateLine SET ProductLine=N'0007' WHERE BatchId=@batch AND SourceCodeText=N'AGBS';",tx,("@batch",first.Id));
        var second=await Batch(2,7m,9m);var r2=await Review(second.Id,first.Id,"REVISION");var a2=await Release(r2,second.Id,second.Content[0],2,a1);await Active(second.Id);
        var revision=await Read();Check(revision.Sites[0].ReleaseId==a2&&revision.Sites[0].SiteVersion==2&&revision.Sites[1].ReleaseId==b1&&revision.Sites[1].SourceBatchId==first.Id,"revision retains unaffected historical source batch");
        var revisedDownload=await Download("1000");var retainedDownload=await Download("6000");
        Check(revisedDownload.Identity.ReleaseId==a2&&revisedDownload.Identity.Version==2&&retainedDownload.Identity==downloadB.Identity,"download revision preserves unaffected identity");
        var third=await Batch(3,7m,9m);await Review(third.Id,second.Id,"NO_CHANGE");await Active(third.Id);
        var unchanged=await Read();Check(unchanged.ActiveBatchId==third.Id&&unchanged.Sites[0].ReleaseId==a2&&unchanged.Sites[1].ReleaseId==b1,"no change retains release IDs with new active batch");
        Check((await Download("1000")).Identity==revisedDownload.Identity&&(await Download("6000")).Identity==retainedDownload.Identity,"download no-change retains identities");
        await Active(second.Id);
        await Reject(()=>Read(),"PO_RELEASE_HISTORY_INVALID","older active review blocked even with equal content");
        await Active(third.Id);
        await Exec("UPDATE src.PoUpdateLine SET InvoiceAmount=8 WHERE BatchId=@batch AND SourceCodeText=N'AGBS';",tx,("@batch",third.Id));
        await Reject(()=>Read(),"PO_RELEASE_ACTIVE_CONTENT_MISMATCH","active batch content mismatch blocked");
        await Exec("UPDATE src.PoUpdateLine SET InvoiceAmount=7 WHERE BatchId=@batch AND SourceCodeText=N'AGBS';",tx,("@batch",third.Id));
        var fourth=await Batch(4,7m,null);await Active(fourth.Id);
        await Reject(()=>Read(),"PO_RELEASE_HISTORY_INVALID","active batch without matching review blocked");
        var r4=await Review(fourth.Id,third.Id,"REVISION");var b2=await Release(r4,fourth.Id,fourth.Content[1],2,b1);
        var gone=await Read();Check(gone.Sites[0].ReleaseId==a2&&gone.Sites[1].ReleaseId==b2&&gone.Sites[1].Content.RowCount==0,"empty site revision verified without binding");
        await Reject(()=>Download("6000"),"HANDOFF_NO_SITE_ROWS","empty site download blocked");
        try{await SqlPoReleaseRepository.ReadCurrentAsync(c,tx,p,req,new CancellationToken(true));Check(false,"cancellation honored");}catch(OperationCanceledException){Check(true,"cancellation honored");}
    }
    finally{await tx.RollbackAsync();}
}
Check(Convert.ToInt32(await Scalar("SELECT (SELECT COUNT(*) FROM ingest.PoReleaseReview)+(SELECT COUNT(*) FROM ingest.PoSiteRelease)+(SELECT COUNT(*) FROM ingest.LogisticsHandoffBinding);"))==0,"no persisted release fixtures");
Console.WriteLine($"Completed {count} PO release repository SQL checks. All synthetic DML rolled back; repository SELECT only.");
