using System.Data;
using Microsoft.Data.SqlClient;
using FinanceLogistics.Application.Imports;

using FinanceLogistics.Infrastructure.Imports;
namespace FinanceLogistics.Infrastructure.LogisticsNk;

public sealed partial class SqlNkJobProcessor
{
    private async Task SaveResultAsync(NkJobLease lease, NkSourceProfile profile, ParsedNkFile parsed, NkVerifiedRelease? verified,int periodId,string frozenOptions,CancellationToken ct)
    {
        await using var c = await database.OpenAsync(ct);
        await NkControlledBinding.SetupAsync(c,ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        await SaveWithinAsync(c,tx,lease,profile,parsed,verified,periodId,frozenOptions,ct);
        await tx.CommitAsync(ct);
    }
    // Caller owns the whole transaction; used by the worker and rollback-only integration tests.
    internal static async Task SaveWithinAsync(SqlConnection c,SqlTransaction tx,NkJobLease lease,NkSourceProfile profile,ParsedNkFile parsed,NkVerifiedRelease? verified,int periodId,string frozenOptions,CancellationToken ct)
    {
        // Period before release/requirement reads and job/batch writes, never job -> period.
        await NkControlledBinding.LockPeriodAsync(c,tx,periodId,ct);
        if(parsed.Errors==0)
        {
            try
            {
                if(verified is null||!profile.IsR1Layout)throw new PoImportFault(409,"NK_HANDOFF_REQUIRED","Download the current Finance release workbook.");
                var expected=await NkControlledBinding.RequireCurrentAsync(c,tx,verified.Identity,periodId,profile,ct);
                NkControlledBinding.RequireParsed(expected,profile,parsed,ct);
            }
            catch(PoImportFault e){parsed.Issues.Add(new("ERROR",e.Code,null,e.Message));}
        }
        // Fence stale workers: both lease owner and attempt must still match while holding the job lock.
        await using (var guard = c.Command("""
            UPDATE ops.ProcessingJob WITH(UPDLOCK,HOLDLOCK) SET LeaseUntilUtc=DATEADD(minute,5,SYSUTCDATETIME())
            WHERE JobId=@job AND JobType='NK_VALIDATE' AND IdempotencyKey=CONCAT('nk-validate:',@batch) AND Status='RUNNING' AND LeaseOwner=@owner AND AttemptCount=@attempt
              AND LeaseUntilUtc>SYSUTCDATETIME();
            """, tx, ("@job", lease.JobId), ("@batch",lease.BatchId), ("@owner", lease.Owner), ("@attempt", lease.Attempt)))
            if (await guard.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Lease lost before commit.");
        await using var batch=c.Command("""
            SELECT b.Status,b.ParsingOptionsJson,b.RequirementId,b.SourceCode,b.Kind,b.IngestionMode,r.PeriodId,r.ScopeCode,f.Sha256
            FROM ingest.ImportBatch b WITH(UPDLOCK,HOLDLOCK) JOIN ingest.SubmissionRequirement r ON r.RequirementId=b.RequirementId
            JOIN ingest.StoredFile f ON f.FileId=b.FileId WHERE b.BatchId=@batch;
            """,tx,("@batch",lease.BatchId));
        var state=(await batch.RowsAsync(ct)).Single();
        if(state.Text("Status")!="VALIDATING"||state.Text("Kind")!="DATA"||state.Text("IngestionMode")!="SNAPSHOT"||state.Text("SourceCode")!=profile.SourceCode||state.Text("ScopeCode")!=profile.ScopeCode||state.Int("PeriodId")!=periodId||state.Text("ParsingOptionsJson")!=frozenOptions||
            (verified is not null&&verified.FileSha256!=Convert.ToHexString(state.Bytes("Sha256"))))throw new InvalidOperationException("Batch validation context changed.");
        await using(var existing=c.Command("SELECT COUNT(*) FROM ingest.LogisticsHandoffBinding WHERE LogisticsBatchId=@batch;",tx,("@batch",lease.BatchId)))
            if(Convert.ToInt32(await existing.ExecuteScalarAsync(ct))!=0)throw new InvalidOperationException("Existing immutable binding cannot be replaced.");
        await using (var clear = c.Command($"""
            DELETE {profile.SqlTable} WHERE BatchId=@batch;
            DELETE ingest.ImportIssue WHERE BatchId=@batch;
            DELETE ingest.RawRow WHERE BatchId=@batch;
            """, tx, ("@batch", lease.BatchId))) await clear.ExecuteNonQueryAsync(ct);

        using var raw = new DataTable();
        raw.Columns.Add("BatchId", typeof(long)); raw.Columns.Add("SheetName", typeof(string));
        raw.Columns.Add("RecordNumber", typeof(int)); raw.Columns.Add("CellsJson", typeof(string));
        foreach (var row in parsed.Rows) raw.Rows.Add(lease.BatchId, row.SheetName, row.RecordNumber, PoProfile.Serialize(new NkRawPayload(row.Kind,row.Cells)));
        await BulkAsync(c, tx, "ingest.RawRow", raw, ct);
        await using var readIds = c.Command("SELECT RawRowId,RecordNumber,SheetName FROM ingest.RawRow WHERE BatchId=@batch;", tx, ("@batch", lease.BatchId));
        var ids = (await readIds.RowsAsync(ct)).ToDictionary(r => (r.Text("SheetName"), r.Int("RecordNumber")), r => r.Long("RawRowId"));

        using var lines = new DataTable();
        lines.Columns.Add("BatchId", typeof(long)); lines.Columns.Add("RawRowId", typeof(long));
        lines.Columns.Add("SourceCode", typeof(string));
        foreach(var field in profile.Fields)
            lines.Columns.Add(field.Property,field.Kind switch {NkFieldKind.Number=>typeof(decimal),NkFieldKind.Date=>typeof(DateTime),_=>typeof(string)});
        foreach(var row in parsed.Rows.Where(x=>x.Kind=="DATA"&&x.Line is not null))
        {
            var values=new object[3+profile.Fields.Length];values[0]=lease.BatchId;values[1]=ids[(row.SheetName,row.RecordNumber)];values[2]=profile.SourceCode;
            for(var i=0;i<profile.Fields.Length;i++)
            {var value=row.Line![profile.Fields[i].Property];values[i+3]=value is DateOnly date?date.ToDateTime(TimeOnly.MinValue):value??DBNull.Value;}
            lines.Rows.Add(values);
        }
        await BulkAsync(c,tx,profile.SqlTable,lines,ct);

        // Verify the actual persisted typed values, not merely the parser output.
        // A content mismatch remains INVALID with an error; SQL failures abort the whole transaction.
        if(parsed.Errors==0&&parsed.DataRows>0&&verified is not null)
        {
            try {await NkControlledBinding.InsertAsync(c,tx,lease.BatchId,state.Long("RequirementId"),profile,verified.Identity,ct);}
            catch(PoImportFault e)when(e.Code=="NK_HANDOFF_PERSISTED_MISMATCH"){parsed.Issues.Add(new("ERROR",e.Code,null,e.Message));}
        }
        using var issues = new DataTable();
        issues.Columns.Add("BatchId", typeof(long)); issues.Columns.Add("RawRowId", typeof(long));
        issues.Columns.Add("Severity", typeof(string)); issues.Columns.Add("IssueCode", typeof(string));
        issues.Columns.Add("ColumnName", typeof(string)); issues.Columns.Add("Message", typeof(string));
        foreach (var issue in parsed.Issues)
        {
            object rowId = issue.RecordNumber is int number && issue.SheetName is string sheet
                && ids.TryGetValue((sheet, number), out var id) ? id : DBNull.Value;
            issues.Rows.Add(lease.BatchId, rowId, issue.Severity, issue.Code, (object?)issue.Column ?? DBNull.Value, issue.Message);
        }
        await BulkAsync(c, tx, "ingest.ImportIssue", issues, ct);
        var status = parsed.Errors == 0 && parsed.DataRows > 0 ? "READY" : "INVALID";
        await using var finish = c.Command("""
            UPDATE ingest.ImportBatch SET Status=@status,TotalRows=@rows,ErrorCount=@errors,WarningCount=@warnings WHERE BatchId=@batch AND Status='VALIDATING';
            IF @@ROWCOUNT<>1 THROW 51410,'NK batch changed.',1;
            UPDATE ops.ProcessingJob SET Status='SUCCEEDED',CompletedAtUtc=SYSUTCDATETIME(),
                LeaseOwner=NULL,LeaseUntilUtc=NULL,LastErrorCode=NULL WHERE JobId=@job AND Status='RUNNING' AND LeaseOwner=@owner AND AttemptCount=@attempt AND LeaseUntilUtc>SYSUTCDATETIME();
            IF @@ROWCOUNT<>1 THROW 51411,'NK lease lost.',1;
            """, tx, ("@status", status), ("@rows", parsed.DataRows), ("@errors", parsed.Errors),
            ("@warnings", parsed.Warnings), ("@batch", lease.BatchId), ("@job", lease.JobId),("@owner",lease.Owner),("@attempt",lease.Attempt));
        await finish.ExecuteNonQueryAsync(ct);
        await PoSql.AuditAsync(c, tx, null, "NK_VALIDATED", lease.BatchId, Guid.NewGuid(), null,
            new { status, totalRows = parsed.DataRows, errorCount = parsed.Errors, warningCount = parsed.Warnings, jobId = PoProfile.Id(lease.JobId), releaseId = status=="READY"?PoProfile.Id(verified!.Identity.ReleaseId):null }, ct);
    }
    private static async Task BulkAsync(SqlConnection c, SqlTransaction tx, string table, DataTable data, CancellationToken ct)
    {
        if (data.Rows.Count == 0) return;
        using var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx)
        { DestinationTableName = table, BatchSize = 1000, BulkCopyTimeout = 90 };
        foreach (DataColumn column in data.Columns) bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        await bulk.WriteToServerAsync(data, ct);
    }
}
