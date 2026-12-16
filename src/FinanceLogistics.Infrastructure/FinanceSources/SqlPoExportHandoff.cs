using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.Imports;

namespace FinanceLogistics.Infrastructure.FinanceSources;

public sealed record ExportReleaseStatus(string State,string? ActiveBatchId,bool RequiresReason,int? Rows1000,int? Rows6000);
public sealed record ExportSiteStatus(string State);
public sealed record ExportDownload(string FileName,byte[] Content);

public sealed class SqlPoExportHandoff(PoDatabase database)
{
    private static PoImportFault Block(string code)=>new(409,code,"Export handoff is not available: "+code);
    private const string ContextSql="""
        SELECT r.RequirementId,r.ActiveBatchId,p.StartDate,p.EndDateExclusive,p.PeriodCode,p.Status AS PeriodStatus,b.TotalRows,
            CASE WHEN b.Status='COMMITTED' AND b.Kind='DATA' AND b.IngestionMode='SNAPSHOT' AND b.ErrorCount=0 AND b.TotalRows BETWEEN 1 AND 10000
                      AND t.Status='APPROVED' AND JSON_VALUE(t.DefinitionJson,'$.profile')='PO_EXPORT_XLSX_V1_MONTHLY'
                      AND NOT EXISTS(SELECT 1 FROM ingest.ImportIssue i WHERE i.BatchId=b.BatchId AND i.Severity='ERROR')
                 THEN 1 ELSE 0 END AS Eligible
        FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
        LEFT JOIN ingest.ImportBatch b ON b.BatchId=r.ActiveBatchId AND b.RequirementId=r.RequirementId AND b.SourceCode='PO_EXPORT'
        LEFT JOIN cfg.TemplateVersion t ON t.TemplateVersionId=b.TemplateVersionId AND t.SourceCode='PO_EXPORT'
        WHERE r.PeriodId=@period AND r.SourceCode='PO_EXPORT' AND r.ScopeCode='FINANCE_SHARED';
        """;
    private static async Task VerifyDevAsync(SqlConnection c,CancellationToken ct)
    {
        await using var cmd=c.Command("SELECT CASE WHEN DB_NAME()=N'FinanceLogistics_Dev_M1_Portal_Test' AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1 THEN 1 ELSE 0 END;");
        if(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct))!=1)throw Block("EXPORT_DEV_ONLY");
    }
    private static async Task<Dictionary<string,object?>?> ContextAsync(SqlConnection c,SqlTransaction? tx,int period,CancellationToken ct)
    {
        await using var cmd=c.Command(ContextSql,tx,("@period",period));
        return (await cmd.RowsAsync(ct)).SingleOrDefault();
    }
    private static async Task<ExportReleaseStatus> StatusAsync(SqlConnection c,SqlTransaction? tx,int period,CancellationToken ct)
    {
        var context=await ContextAsync(c,tx,period,ct);
        if(context is null||context["ActiveBatchId"] is not long batch||context.Int("Eligible")!=1)return new("NOT_CONFIRMED",null,false,null,null);
        await using var cmd=c.Command("SELECT BatchId,SiteCode,[RowCount] FROM ingest.PoExportSiteRelease WHERE PeriodId=@period;",tx,("@period",period));
        var all=await cmd.RowsAsync(ct);
        var current=all.Where(x=>x.Long("BatchId")==batch).ToArray();
        var id=PoProfile.Id(batch);
        if(current.Length==2&&current.Select(x=>x.Text("SiteCode")).Order().SequenceEqual(new[]{"1000","6000"}))
        {
            if(current.Sum(x=>x.Int("RowCount"))!=context.Int("TotalRows"))throw Block("EXPORT_RELEASE_INCONSISTENT");
            return new("RELEASED",id,false,current.Single(x=>x.Text("SiteCode")=="1000").Int("RowCount"),current.Single(x=>x.Text("SiteCode")=="6000").Int("RowCount"));
        }
        if(current.Length!=0)throw Block("EXPORT_RELEASE_INCONSISTENT");
        if(context.Text("PeriodStatus")!="OPEN")return new("PERIOD_NOT_OPEN",id,all.Count!=0,null,null);
        int n1000=0,n6000=0;
        await using(var orderCmd=c.Command("SELECT OrderReference FROM src.PoExportLine WHERE BatchId=@batch AND SourceCode='PO_EXPORT';",tx,("@batch",batch)))
        await using(var reader=await orderCmd.ExecuteReaderAsync(ct))
        {
            while(await reader.ReadAsync(ct))
            {
                switch(FinanceSourceProfiles.ResolvePoExportSite(reader.GetString(0)))
                {case "1000":n1000++;break;case "6000":n6000++;break;default:throw Block("EXPORT_SITE_INVALID");}
                if(n1000+n6000>FinanceSourceProfiles.MaxRows)throw Block("EXPORT_ROW_LIMIT");
            }
        }
        if(n1000+n6000!=context.Int("TotalRows"))throw Block("EXPORT_ROW_COUNT_MISMATCH");
        return new("READY_TO_RELEASE",id,all.Count!=0,n1000,n6000);
    }
    public async Task<ExportReleaseStatus> FinanceStatusAsync(int period,long actor,CancellationToken ct)
    {
        await using var c=await database.OpenAsync(ct);await VerifyDevAsync(c,ct);
        await FinanceSourceSql.RequireFinanceAsync(c,null,actor,"PO_EXPORT",ct);
        return await StatusAsync(c,null,period,ct);
    }
    public async Task<ExportReleaseStatus> ReleaseAsync(int period,long expectedBatch,long actor,string? reason,Guid correlation,CancellationToken ct)
    {
        reason=reason?.Trim();
        if(expectedBatch<=0||reason?.Length>1000)throw new PoImportFault(400,"EXPORT_RELEASE_INPUT_INVALID","Select the active batch and a reason of at most 1000 characters.");
        await using var c=await database.OpenAsync(ct);await VerifyDevAsync(c,ct);
        await using var tx=(SqlTransaction)await c.BeginTransactionAsync(ct);
        // Same lock order as Finance Confirm: period -> requirement -> batch.
        await using(var cmd=c.Command("SELECT PeriodId FROM cfg.ReportingPeriod WITH(UPDLOCK,HOLDLOCK) WHERE PeriodId=@period;",tx,("@period",period)))
            await cmd.ExecuteScalarAsync(ct);
        await using(var cmd=c.Command("SELECT RequirementId FROM ingest.SubmissionRequirement WITH(UPDLOCK,HOLDLOCK) WHERE PeriodId=@period AND SourceCode='PO_EXPORT' AND ScopeCode='FINANCE_SHARED';",tx,("@period",period)))
            await cmd.ExecuteScalarAsync(ct);
        await FinanceSourceSql.RequireFinanceAsync(c,tx,actor,"PO_EXPORT",ct);
        var context=await ContextAsync(c,tx,period,ct);
        if(context is null||context["ActiveBatchId"] is not long active||active!=expectedBatch||context.Int("Eligible")!=1)throw Block("EXPORT_ACTIVE_BATCH_CHANGED");
        var status=await StatusAsync(c,tx,period,ct);
        if(status.State=="RELEASED"){await tx.CommitAsync(ct);return status;}
        if(status.State!="READY_TO_RELEASE")throw Block("EXPORT_PERIOD_NOT_OPEN");
        if(status.RequiresReason&&string.IsNullOrWhiteSpace(reason))throw new PoImportFault(400,"EXPORT_REVISION_REASON_REQUIRED","Provide a reason for releasing a revised Finance batch.");
        var start=DateOnly.FromDateTime(context.Date("StartDate"));
        if(start.Day!=1||DateOnly.FromDateTime(context.Date("EndDateExclusive"))!=start.AddMonths(1))throw Block("EXPORT_PERIOD_INVALID");
        // SQL converts exact decimal(38,18) and dates to strings before the .NET reader; no double/decimal rounding.
        var fields=FinanceSourceProfiles.PoExport.Fields.OrderBy(f=>f.Column).Select(f=>f.Kind switch {
            FinanceFieldKind.Number=>$"CONVERT(varchar(60),l.[{f.Property}])",
            FinanceFieldKind.Date=>$"CONVERT(char(10),l.[{f.Property}],23)",
            FinanceFieldKind.Boolean=>$"CASE l.[{f.Property}] WHEN 1 THEN 'TRUE' WHEN 0 THEN 'FALSE' END",
            _=>$"l.[{f.Property}]"
        });
        var rows=new List<string?[]>();
        await using(var cmd=c.Command($"SELECT {string.Join(",",fields)} FROM src.PoExportLine l WITH(HOLDLOCK) JOIN ingest.RawRow r ON r.RawRowId=l.RawRowId AND r.BatchId=l.BatchId WHERE l.BatchId=@batch AND l.SourceCode='PO_EXPORT' ORDER BY r.RawRowId;",tx,("@batch",active)))
        await using(var reader=await cmd.ExecuteReaderAsync(ct))
        {
            while(await reader.ReadAsync(ct))
            {
                if(rows.Count>=FinanceSourceProfiles.MaxRows)throw Block("EXPORT_ROW_LIMIT");
                var row=new string?[22];for(var i=0;i<row.Length;i++)row[i]=reader.IsDBNull(i)?null:reader.GetString(i);
                rows.Add(row);
            }
        }
        if(rows.Count!=context.Int("TotalRows"))throw Block("EXPORT_ROW_COUNT_MISMATCH");
        IReadOnlyList<ExportSiteWorkbook> files;
        try{files=PoExportWorkbook.Generate(start,rows,ct);}catch(InvalidDataException){throw Block("EXPORT_WORKBOOK_INVALID");}
        foreach(var file in files)
        {
            await using var cmd=c.Command("""
                INSERT ingest.PoExportSiteRelease(RequirementId,PeriodId,BatchId,SiteCode,[RowCount],Workbook,WorkbookSha256,ReleasedByUserId,Reason)
                VALUES(@req,@period,@batch,@site,@rows,@workbook,@hash,@actor,@reason);
                """,tx,("@req",context.Long("RequirementId")),("@period",period),("@batch",active),("@site",file.SiteCode),
                ("@rows",file.RowCount),("@workbook",file.Content),("@hash",file.Content is null?null:SHA256.HashData(file.Content)),("@actor",actor),("@reason",reason));
            cmd.Parameters["@workbook"].SqlDbType=System.Data.SqlDbType.VarBinary;
            cmd.Parameters["@workbook"].Size=-1;
            cmd.Parameters["@hash"].SqlDbType=System.Data.SqlDbType.Binary;
            cmd.Parameters["@hash"].Size=32;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var result=await StatusAsync(c,tx,period,ct);
        await PoSql.AuditAsync(c,tx,actor,"PO_EXPORT_RELEASED",active,correlation,null,new {periodId=period,result.Rows1000,result.Rows6000,reason},ct);
        await tx.CommitAsync(ct);
        return result;
    }
    // Only the requested authorized site's record is selected. No other-site counts or identifiers leave this method.
    private async Task<Dictionary<string,object?>?> SiteAsync(string site,int period,bool includeFile,CancellationToken ct)
    {
        if(site is not ("1000" or "6000"))throw Block("EXPORT_SITE_INVALID");
        await using var c=await database.OpenAsync(ct);await VerifyDevAsync(c,ct);
        var columns=includeFile?",rel.Workbook,rel.WorkbookSha256":"";
        await using var cmd=c.Command($"""
            SELECT rel.[RowCount],p.PeriodCode{columns}
            FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
            JOIN ingest.ImportBatch b ON b.BatchId=r.ActiveBatchId AND b.RequirementId=r.RequirementId AND b.SourceCode='PO_EXPORT' AND b.Status='COMMITTED' AND b.ErrorCount=0
            JOIN ingest.PoExportSiteRelease rel ON rel.BatchId=b.BatchId AND rel.RequirementId=r.RequirementId AND rel.PeriodId=p.PeriodId AND rel.SiteCode=@site
            JOIN cfg.SourceType s ON s.SourceCode=r.SourceCode AND s.IsActive=1
            WHERE r.PeriodId=@period AND r.SourceCode='PO_EXPORT' AND r.ScopeCode='FINANCE_SHARED'
              AND EXISTS(SELECT 1 FROM ingest.SubmissionRequirement x WHERE x.PeriodId=p.PeriodId AND x.SourceCode=@source AND x.ScopeCode=@scope);
            """,null,("@site",site),("@period",period),("@source","XK_"+site),("@scope","SITE_"+site));
        return (await cmd.RowsAsync(ct)).SingleOrDefault();
    }
    public async Task<ExportSiteStatus> SiteStatusAsync(string site,int period,CancellationToken ct)
    {
        var row=await SiteAsync(site,period,false,ct);
        return new(row is null?"NOT_RELEASED":row.Int("RowCount")==0?"NO_SITE_ROWS":"RELEASED");
    }
    public async Task<ExportDownload> DownloadAsync(string site,int period,CancellationToken ct)
    {
        var row=await SiteAsync(site,period,true,ct);
        if(row is null)throw Block("EXPORT_NOT_RELEASED");
        if(row.Int("RowCount")==0)throw Block("EXPORT_NO_SITE_ROWS");
        var bytes=row.Bytes("Workbook");var hash=row.Bytes("WorkbookSha256");
        if(bytes.Length==0||bytes.LongLength>FinanceSourceProfiles.MaxBytes||!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),hash))throw Block("EXPORT_WORKBOOK_INTEGRITY_FAILED");
        return new(PoExportWorkbook.FileName(site,row.Text("PeriodCode")),bytes);
    }
}
