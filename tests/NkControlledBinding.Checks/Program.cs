using System.Data;
using System.Security.Cryptography;
using FinanceLogistics.Infrastructure.LogisticsNk;
using FinanceLogistics.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using Microsoft.Data.SqlClient;

var count=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);count++;}
async Task Reject(Func<Task> action,string code,string name){try{await action();}catch(PoImportFault e)when(e.Code==code){Check(true,name);return;}Check(false,name);}
var keys=new EphemeralDataProtectionProvider();
var tokenService=new PoWorkbookReleaseToken(keys);
var verifier=new NkApiWorkbookVerifier(keys);
if(args.Length==0)
{
    var start=new DateOnly(2026,12,1);var row=new PoUpdateLine{BatchId=71,SourceCodeText="AGBS",ReceiptNumber="0001",TransactionDate=start,InvoiceAmount=7m,ProductLine="0007"};
    var expected=PoHandoffReconciliation.FromFinance(13,start,71,[row])[0];
    var file=PoHandoffGenerator.Generate(13,71,start,[row]).Sites[0];
    var profile=NkSourceProfiles.Get("NK_1000",file.Profile);
    var identity=new PoReleaseIdentity(101,13,start,"1000",1,profile.Code,PoHandoffReconciliation.FingerprintVersion,expected.Fingerprint,expected.RowCount);
    var bytes=PoReleaseWorkbookMetadata.Attach(file.Content!,tokenService.Issue(identity));var hash=SHA256.HashData(bytes);
    NkVerifiedRelease Verify()=>NkControlledBinding.VerifyUpload(bytes,hash,13,profile,verifier);
    var frozen=Verify();var options=PoProfile.Serialize(new{verifiedRelease=frozen});
    Check(frozen.Identity==identity&&frozen.FileSha256==Convert.ToHexString(hash),"API verifies exact workbook identity and file hash");
    Check(NkControlledBinding.ReadFrozen(options,bytes,hash)==frozen,"worker reads server-frozen context without Data Protection key");
    await Reject(()=>Task.FromResult(NkControlledBinding.VerifyUpload(bytes,hash,13,profile,null)),"NK_HANDOFF_REQUIRED","direct upload without API verifier blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.VerifyUpload(bytes,hash,14,profile,verifier)),"NK_HANDOFF_METADATA_INVALID","wrong period blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.VerifyUpload(bytes,hash,13,NkSourceProfiles.Get("NK_6000",NkSourceProfiles.R1Site6000Code),verifier)),"NK_HANDOFF_METADATA_INVALID","wrong site blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.VerifyUpload(bytes,hash,13,profile,new NkApiWorkbookVerifier(new EphemeralDataProtectionProvider()))),"NK_HANDOFF_METADATA_INVALID","wrong Data Protection key blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.VerifyUpload(bytes,new byte[32],13,profile,verifier)),"SOURCE_HASH_MISMATCH","upload hash mismatch blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.VerifyUpload(file.Content!,SHA256.HashData(file.Content!),13,profile,verifier)),"NK_HANDOFF_METADATA_INVALID","missing metadata blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.ReadFrozen("{}",bytes,hash)),"NK_HANDOFF_METADATA_INVALID","missing frozen context blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.ReadFrozen(options,bytes,new byte[32])),"NK_HANDOFF_METADATA_INVALID","worker hash mismatch blocked");
    await Reject(()=>Task.FromResult(NkControlledBinding.ReadFrozen(PoProfile.Serialize(new{verifiedRelease=frozen with{TokenSha256=new string('0',64)}}),bytes,hash)),"NK_HANDOFF_METADATA_INVALID","worker envelope mismatch blocked");
    ParsedNkFile Parse(){using var stream=new MemoryStream(bytes);return new NkFileParser().Parse(stream,file.FileName,profile.SourceCode,new("SELECTED_MONTH",start,start.AddMonths(1),true,10000,"WARNING"),profileCode:profile.Code);}
    var parsed=Parse();NkControlledBinding.RequireParsed(expected,profile,parsed,default);Check(parsed.Errors==0,"exact parsed content accepted");
    parsed.Rows[0].Line!["AwbBlNumber"]="SYNTHETIC";NkControlledBinding.RequireParsed(expected,profile,parsed,default);Check(true,"Logistics-only edit accepted");
    parsed.Rows[0].Line!["ProductLine"]="changed";await Reject(()=>{NkControlledBinding.RequireParsed(expected,profile,parsed,default);return Task.CompletedTask;},"NK_HANDOFF_CONTENT_MISMATCH","Finance field edit blocked");
    await Reject(()=>new SqlNkImportService(new PoDatabase("invalid"),null!,profile).ConfirmAtomicallyAsync(new(71,1,new byte[7],true,Guid.NewGuid()),default),"INVALID_CONFIRM","invalid rowversion blocked before SQL");
    // HF42: highlighted copy must preserve release metadata and exact typed content.
    var marks=new FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.Mark[]{new(profile.Sheet,2,1,false),new(profile.Sheet,2,1,true),new(profile.Sheet,2,44,false)};
    var painted=FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.Paint(bytes,marks);
    Check(PoReleaseWorkbookMetadata.Read(painted)==PoReleaseWorkbookMetadata.Read(bytes),"HF42 review preserves controlled NK metadata");
    using(var paintedStream=new MemoryStream(painted))
    {
        var reviewed=new NkFileParser().Parse(paintedStream,file.FileName,profile.SourceCode,new("SELECTED_MONTH",start,start.AddMonths(1),true,10000,"WARNING"),profileCode:profile.Code);
        NkControlledBinding.RequireParsed(expected,profile,reviewed,default);Check(reviewed.Errors==0,"HF42 review changes no Finance or Logistics value");
    }
    using(var archive=new System.IO.Compression.ZipArchive(new MemoryStream(painted),System.IO.Compression.ZipArchiveMode.Read))
    {
        System.Xml.Linq.XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        System.Xml.Linq.XDocument Part(string name){using var stream=archive.GetEntry(name)!.Open();return System.Xml.Linq.XDocument.Load(stream);}
        var sheet=Part("xl/worksheets/sheet1.xml");var styles=Part("xl/styles.xml");
        string Fill(string address){var cell=sheet.Descendants(ns+"c").Single(c=>(string?)c.Attribute("r")==address);var xf=styles.Root!.Element(ns+"cellXfs")!.Elements(ns+"xf").ElementAt((int)cell.Attribute("s")!);var fill=styles.Root!.Element(ns+"fills")!.Elements(ns+"fill").ElementAt((int)xf.Attribute("fillId")!);return (string)fill.Descendants(ns+"fgColor").Single().Attribute("rgb")!;}
        Check(Fill("A2")=="FFFCE8E6","HF42 ERROR takes precedence over WARNING");
        Check(Fill("AR2")=="FFFFF2CC"&&sheet.Descendants(ns+"c").Single(c=>(string?)c.Attribute("r")=="AR2").Element(ns+"v")==null,"HF42 required blank is colored without inventing a value");
    }
    var twice=FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.Paint(painted,[new(profile.Sheet,2,1,false)]);
    Check(PoReleaseWorkbookMetadata.Read(twice)==PoReleaseWorkbookMetadata.Read(bytes),"HF42 existing style workbook still retains metadata");
    try{FinanceLogistics.Api.Assets.HighlightedReviewWorkbook.Paint(bytes,[new("wrong sheet",2,1,true)]);Check(false,"HF42 rejects wrong sheet");}catch(InvalidDataException){Check(true,"HF42 rejects wrong sheet");}
    Console.WriteLine($"Completed {count} NK controlled binding offline checks.");return;
}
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
        Task<PoReleasedWorkbook> Download(string site)=>SqlPoReleasedDownload.ReadWithinAsync(c,tx,site,p);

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
        var first=await Batch(1,7m,9m);await Active(first.Id);

        var review=await Review(first.Id,null,"FIRST_RELEASE");
        var a1=await Release(review,first.Id,first.Content[0],1,null);var b1=await Release(review,first.Id,first.Content[1],1,null);
        var releasedA=await Download("1000");var releasedB=await Download("6000");
        async Task<(NkJobLease Lease,NkSourceProfile Profile,NkVerifiedRelease Context,string Options,ParsedNkFile Parsed)> Nk(PoReleasedWorkbook released,int version)
        {
            var identity=released.Identity;var nkProfile=NkSourceProfiles.Get("NK_"+identity.SiteCode,identity.Profile);
            var nkReq=await Scalar("SELECT RequirementId FROM ingest.SubmissionRequirement WHERE PeriodId=@p AND SourceCode=@source AND ScopeCode=@scope;",tx,("@p",p),("@source",nkProfile.SourceCode),("@scope",nkProfile.ScopeCode));
            if(nkReq is null)nkReq=await Scalar("INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,PolicySnapshotJson) VALUES(@p,@source,@scope,N'{}'); SELECT SCOPE_IDENTITY();",tx,("@p",p),("@source",nkProfile.SourceCode),("@scope",nkProfile.ScopeCode));
            var nkDefinition=PoProfile.Serialize(new{profile=nkProfile.Code,schemaVersion=nkProfile.SchemaVersion,sheet=nkProfile.Sheet,headerStart=1,headerEnd=nkProfile.HeaderRows.Length,dataStart=nkProfile.DataStart,formulaPolicy=nkProfile.FormulaPolicy});
            var nkTemplate=Convert.ToInt64(await Scalar("INSERT cfg.TemplateVersion(SourceCode,VersionNo,Status,DefinitionJson,ApprovedByUserId,ApprovedAtUtc) SELECT @source,COALESCE(MAX(VersionNo),0)+1,'APPROVED',@def,@actor,SYSUTCDATETIME() FROM cfg.TemplateVersion WHERE SourceCode=@source; SELECT SCOPE_IDENTITY();",tx,("@source",nkProfile.SourceCode),("@def",nkDefinition),("@actor",actor)));
            var bytes=PoReleaseWorkbookMetadata.Attach(released.File.Content!,tokenService.Issue(identity));var sha=SHA256.HashData(bytes);
            var context=NkControlledBinding.VerifyUpload(bytes,sha,p,nkProfile,verifier);
            var nkFile=Convert.ToInt64(await Scalar("INSERT ingest.StoredFile(StorageKey,OriginalName,MediaType,SizeBytes,Sha256,Purpose,CreatedByUserId) VALUES(CONCAT('NK_BINDING_TEST_',NEWID()),N'SYNTHETIC.xlsx','application/octet-stream',@size,@hash,'INPUT',@actor); SELECT SCOPE_IDENTITY();",tx,("@size",bytes.Length),("@hash",sha),("@actor",actor)));
            var nkOptions=PoProfile.Serialize(new{verifiedRelease=context,profile=nkProfile.Code});
            var id=Convert.ToInt64(await Scalar("INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,UploadedByUserId) VALUES(@req,@source,@template,@file,@version,'DATA','VALIDATING','SNAPSHOT',@options,@actor); SELECT SCOPE_IDENTITY();",tx,("@req",Convert.ToInt64(nkReq)),("@source",nkProfile.SourceCode),("@template",nkTemplate),("@file",nkFile),("@version",version),("@options",nkOptions),("@actor",actor)));
            var owner=Guid.NewGuid().ToString("N");
            var job=Convert.ToInt64(await Scalar("INSERT ops.ProcessingJob(JobType,IdempotencyKey,PayloadJson,Status,AttemptCount,AvailableAtUtc,LeaseOwner,LeaseUntilUtc) VALUES('NK_VALIDATE',CONCAT('nk-validate:',@batch),N'{}','RUNNING',1,SYSUTCDATETIME(),@owner,DATEADD(minute,5,SYSUTCDATETIME())); SELECT SCOPE_IDENTITY();",tx,("@batch",id),("@owner",owner)));
            using var stream=new MemoryStream(bytes);var parsed=new NkFileParser().Parse(stream,released.File.FileName,nkProfile.SourceCode,new("SELECTED_MONTH",start,start.AddMonths(1),true,10000,nkProfile.SiteCode=="1000"?"WARNING":null),profileCode:nkProfile.Code);
            if(parsed.Errors!=0)throw new Exception("Unexpected parser errors in synthetic binding fixture.");
            return (new(job,id,owner,1),nkProfile,context,nkOptions,parsed);
        }
        Task Save((NkJobLease Lease,NkSourceProfile Profile,NkVerifiedRelease Context,string Options,ParsedNkFile Parsed) n,NkVerifiedRelease? context)=>SqlNkJobProcessor.SaveWithinAsync(c,tx,n.Lease,n.Profile,n.Parsed,context,p,n.Options,default);
        async Task<string?> Status(long batch)=>(string?)await Scalar("SELECT Status FROM ingest.ImportBatch WHERE BatchId=@batch",tx,("@batch",batch));
        async Task<int> Bindings(long batch)=>Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.LogisticsHandoffBinding WHERE LogisticsBatchId=@batch",tx,("@batch",batch)));
        async Task<int> Typed(long batch)=>Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM src.LogisticsNkLine WHERE BatchId=@batch",tx,("@batch",batch)));
        async Task<int> Issue(long batch,string code)=>Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.ImportIssue WHERE BatchId=@batch AND IssueCode=@code AND Severity='ERROR'",tx,("@batch",batch),("@code",code)));
        var a=await Nk(releasedA,1);a.Parsed.Rows[0].Line!["AwbBlNumber"]="SYNTHETIC";await Save(a,a.Context);
        Check(await Status(a.Lease.BatchId)=="READY"&&await Bindings(a.Lease.BatchId)==1&&await Typed(a.Lease.BatchId)==1,"site 1000 READY and binding written atomically");
        Check(Convert.ToInt64(await Scalar("SELECT ReleaseId FROM ingest.LogisticsHandoffBinding WHERE LogisticsBatchId=@batch",tx,("@batch",a.Lease.BatchId)))==a1,"site 1000 correct release identity");
        var b=await Nk(releasedB,1);await Save(b,b.Context);
        Check(await Status(b.Lease.BatchId)=="READY"&&await Bindings(b.Lease.BatchId)==1&&Convert.ToInt64(await Scalar("SELECT ReleaseId FROM ingest.LogisticsHandoffBinding WHERE LogisticsBatchId=@batch",tx,("@batch",b.Lease.BatchId)))==b1,"site 6000 independent binding");
        async Task ConfirmBinding((NkJobLease Lease,NkSourceProfile Profile,NkVerifiedRelease Context,string Options,ParsedNkFile Parsed) n)
        {
            var requirementId=Convert.ToInt64(await Scalar("SELECT RequirementId FROM ingest.ImportBatch WHERE BatchId=@batch",tx,("@batch",n.Lease.BatchId)));
            await NkControlledBinding.RequireConfirmBindingAsync(c,tx,n.Lease.BatchId,requirementId,p,n.Profile,n.Options,n.Context.Identity.RowCount,default);
        }
        await ConfirmBinding(a);await ConfirmBinding(b);Check(true,"Confirm guard accepts both current immutable bindings");
        var edited=await Nk(releasedA,2);edited.Parsed.Rows[0].Line!["InvoiceAmount"]=8m;await Save(edited,edited.Context);
        Check(await Status(edited.Lease.BatchId)=="INVALID"&&await Bindings(edited.Lease.BatchId)==0&&await Issue(edited.Lease.BatchId,"NK_HANDOFF_CONTENT_MISMATCH")==1,"edited Finance field invalid without binding");
        await Reject(()=>ConfirmBinding(edited),"NK_HANDOFF_BINDING_REQUIRED","Confirm guard rejects invalid batch without binding");
        var missing=await Nk(releasedA,3);await Save(missing,null);
        Check(await Status(missing.Lease.BatchId)=="INVALID"&&await Bindings(missing.Lease.BatchId)==0&&await Issue(missing.Lease.BatchId,"NK_HANDOFF_REQUIRED")==1,"missing verified context invalid");
        var lost=await Nk(releasedA,4);tx.Save("lease_lost");
        try{await Save((lost.Lease with{Owner="wrong-owner"},lost.Profile,lost.Context,lost.Options,lost.Parsed),lost.Context);throw new Exception("Expected lease fence");}catch(InvalidOperationException e)when(e.Message.Contains("Lease lost")){Check(true,"stale worker fenced");}
        tx.Rollback("lease_lost");Check(await Status(lost.Lease.BatchId)=="VALIDATING"&&await Typed(lost.Lease.BatchId)==0&&await Bindings(lost.Lease.BatchId)==0,"lease rejection leaves no validation writes");
        await Save(lost,lost.Context);Check(await Status(lost.Lease.BatchId)=="READY"&&await Bindings(lost.Lease.BatchId)==1,"valid owner can retry");
        var rounded=await Nk(releasedA,5);
        // Persisted check exercised separately against actual stored SQL values in the same transaction.
        await Exec("UPDATE src.LogisticsNkLine SET InvoiceAmount=8 WHERE BatchId=@batch",tx,("@batch",a.Lease.BatchId));
        await Reject(()=>NkControlledBinding.RequirePersistedAsync(c,tx,a.Lease.BatchId,a.Profile,first.Content[0],default),"NK_HANDOFF_PERSISTED_MISMATCH","actual typed row mismatch detected");
        await Exec("UPDATE src.LogisticsNkLine SET InvoiceAmount=7 WHERE BatchId=@batch",tx,("@batch",a.Lease.BatchId));
        await Exec("SET XACT_ABORT OFF;",tx);tx.Save("binding_fault");
        await Exec("ALTER TABLE ingest.LogisticsHandoffBinding WITH NOCHECK ADD CONSTRAINT CK_FT02B_TEST_BINDING_FAIL CHECK(LogisticsBatchId<0);",tx);
        try{await Save(rounded,rounded.Context);throw new Exception("Expected binding failure");}catch(SqlException e)when(e.Number==547&&e.Message.Contains("CK_FT02B_TEST_BINDING_FAIL")){Check(true,"binding insert failure injected");}
        tx.Rollback("binding_fault");Check(await Status(rounded.Lease.BatchId)=="VALIDATING"&&await Bindings(rounded.Lease.BatchId)==0&&await Typed(rounded.Lease.BatchId)==0,"binding failure rolls back typed rows and status");
        tx.Save("audit_fault");await Exec("ALTER TABLE ops.AuditEvent WITH NOCHECK ADD CONSTRAINT CK_FT02B_TEST_AUDIT_FAIL CHECK(ActionCode<>'NK_VALIDATED');",tx);
        try{await Save(rounded,rounded.Context);throw new Exception("Expected audit failure");}catch(SqlException e)when(e.Number==547&&e.Message.Contains("CK_FT02B_TEST_AUDIT_FAIL")){Check(true,"audit failure after binding injected");}
        tx.Rollback("audit_fault");Check(await Status(rounded.Lease.BatchId)=="VALIDATING"&&await Bindings(rounded.Lease.BatchId)==0&&await Typed(rounded.Lease.BatchId)==0&&Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM ingest.RawRow WHERE BatchId=@batch",tx,("@batch",rounded.Lease.BatchId)))==0,"audit failure rolls back binding and raw/typed rows");
        await Exec("SET XACT_ABORT ON;",tx);await Save(rounded,rounded.Context);Check(await Status(rounded.Lease.BatchId)=="READY"&&await Bindings(rounded.Lease.BatchId)==1,"retry after rolled-back failure succeeds");
        var stale=await Nk(releasedA,6);var retained=await Nk(releasedB,2);
        var second=await Batch(2,8m,9m);var r2=await Review(second.Id,first.Id,"REVISION");var a2=await Release(r2,second.Id,second.Content[0],2,a1);await Active(second.Id);
        await Reject(()=>ConfirmBinding(a),"NK_HANDOFF_STALE","Confirm guard rejects previously READY workbook after release revision");
        await ConfirmBinding(b);Check(true,"Confirm guard preserves unaffected site binding after revision");
        await Save(stale,stale.Context);Check(await Status(stale.Lease.BatchId)=="INVALID"&&await Bindings(stale.Lease.BatchId)==0&&await Issue(stale.Lease.BatchId,"NK_HANDOFF_STALE")==1,"revision invalidates old site 1000 workbook");
        await Save(retained,retained.Context);Check(await Status(retained.Lease.BatchId)=="READY"&&await Bindings(retained.Lease.BatchId)==1,"revision preserves unaffected site 6000");
        var current=await Nk(await Download("1000"),7);await Save(current,current.Context);Check(await Status(current.Lease.BatchId)=="READY"&&Convert.ToInt64(await Scalar("SELECT ReleaseId FROM ingest.LogisticsHandoffBinding WHERE LogisticsBatchId=@batch",tx,("@batch",current.Lease.BatchId)))==a2,"new release accepted");
        var revert=await Batch(3,7m,9m);var r3=await Review(revert.Id,second.Id,"REVISION");await Release(r3,revert.Id,revert.Content[0],3,a2);await Active(revert.Id);
        var old=await Nk(releasedA,8);await Save(old,old.Context);Check(await Status(old.Lease.BatchId)=="INVALID"&&await Issue(old.Lease.BatchId,"NK_HANDOFF_STALE")==1,"A-B-A never reuses original release identity");
    }
    finally{await tx.RollbackAsync();}
}
Check(Convert.ToInt32(await Scalar("SELECT (SELECT COUNT(*) FROM ingest.PoReleaseReview)+(SELECT COUNT(*) FROM ingest.PoSiteRelease)+(SELECT COUNT(*) FROM ingest.LogisticsHandoffBinding)"))==0,"no persisted release fixtures");
Check(Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM sys.check_constraints WHERE name IN ('CK_FT02B_TEST_BINDING_FAIL','CK_FT02B_TEST_AUDIT_FAIL')"))==0,"no persisted fault constraints");
Console.WriteLine($"Completed {count} NK controlled binding SQL checks. All synthetic DML and DDL rolled back.");
