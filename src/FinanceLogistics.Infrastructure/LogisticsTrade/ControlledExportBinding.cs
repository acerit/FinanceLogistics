using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.FinanceSources;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Infrastructure.LogisticsTrade;

// Release is frozen at upload, verified during validation, and rechecked under the
// period lock at Confirm. No reliance on a user-controlled filename or client site.
internal static class ControlledExportBinding
{
    internal static PoImportFault Stale()=>new(409,"EXPORT_RELEASE_CHANGED","Download the current Finance release and upload again.");
    private static PoImportFault Mismatch()=>new(409,"EXPORT_FINANCE_ROWS_CHANGED","Finance rows do not match the released workbook. Fill only W:AB.");
    internal static void RequireProfile(TradeSourceProfile p,string policy)
    {
        using var doc=JsonDocument.Parse(policy);
        var root=doc.RootElement;
        if(!p.IsControlledExport||!root.TryGetProperty("purpose",out var purpose)||purpose.GetString()!="PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF"||
           !root.TryGetProperty("requiredProfile",out var bound)||bound.GetString()!=p.Code)
            throw new PoImportFault(409,"EXPORT_PROFILE_REQUIRED","Use the current released Export workbook.");
    }
    internal static long FrozenId(string options)
    {
        using var d=JsonDocument.Parse(options);
        if(!d.RootElement.TryGetProperty("exportReleaseId",out var id)||!id.TryGetInt64(out var release)||release<=0)throw Stale();
        return release;
    }
    internal static async Task<long> CurrentAsync(SqlConnection c,SqlTransaction? tx,int period,string site,CancellationToken ct)
    {
        if(site is not ("1000" or "6000"))throw Stale();
        await using var cmd=c.Command("""
            SELECT e.ReleaseId FROM ingest.SubmissionRequirement r
            JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId AND p.Status='OPEN'
            JOIN cfg.SourceType s ON s.SourceCode=r.SourceCode AND s.IsActive=1
            JOIN ingest.ImportBatch b ON b.BatchId=r.ActiveBatchId AND b.RequirementId=r.RequirementId AND b.SourceCode='PO_EXPORT' AND b.Status='COMMITTED' AND b.ErrorCount=0
            JOIN ingest.PoExportSiteRelease e ON e.BatchId=b.BatchId AND e.RequirementId=r.RequirementId AND e.PeriodId=p.PeriodId AND e.SiteCode=@site AND e.[RowCount]>0
            WHERE DB_NAME()=N'FinanceLogistics_Dev_M1_Portal_Test' AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1
            AND r.PeriodId=@period AND r.SourceCode='PO_EXPORT' AND r.ScopeCode='FINANCE_SHARED';
            """,tx,("@period",period),("@site",site));
        return await cmd.ExecuteScalarAsync(ct) is long id?id:throw Stale();
    }
    private static string? Canonical(TradeField f,string? value)
    {
        if(value is null)return null;
        if(f.Kind==TradeFieldKind.Number && value.Contains('.'))return value.TrimEnd('0').TrimEnd('.');
        return value;
    }
    private static string? Typed(TradeField f,object? value)=>Canonical(f,value switch
    {
        null=>null, decimal n=>n.ToString(CultureInfo.InvariantCulture), DateOnly d=>d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
        bool b=>b?"TRUE":"FALSE",string s=>s,_=>throw Mismatch()
    });
    private static string Key(IEnumerable<string?> values)=>JsonSerializer.Serialize(values);
    private static void Match(string[] expected,string[] actual)
    {
        // Multiset equality preserves duplicate multiplicity while allowing the user to sort rows.
        Array.Sort(expected,StringComparer.Ordinal);Array.Sort(actual,StringComparer.Ordinal);
        if(!Enumerable.SequenceEqual(expected,actual,StringComparer.Ordinal))throw Mismatch();
    }
    private static async Task<string[]> ExpectedAsync(SqlConnection c,SqlTransaction? tx,TradeSourceProfile profile,int period,long release,CancellationToken ct)
    {
        await using var cmd=c.Command("""
            SELECT [RowCount],Workbook,WorkbookSha256 FROM ingest.PoExportSiteRelease
            WHERE ReleaseId=@release AND PeriodId=@period AND SiteCode=@site AND [RowCount]>0
            AND DB_NAME()=N'FinanceLogistics_Dev_M1_Portal_Test' AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1;
            """,tx,("@release",release),("@period",period),("@site",profile.SiteCode));
        var row=(await cmd.RowsAsync(ct)).SingleOrDefault()??throw Stale();
        var bytes=row.Bytes("Workbook");
        if(bytes.Length==0||bytes.Length>TradeSourceProfiles.MaxBytes||!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),row.Bytes("WorkbookSha256")))throw Stale();
        using var input=new MemoryStream(bytes,false);
        TradeWorkbook book;
        try {book=TradeXlsxReader.Read(input,profile,ct);}catch(InvalidDataException){throw Stale();}
        var fields=profile.Fields.Take(22).ToArray();
        if(!book.Rows.TryGetValue(1,out var headers)||!profile.Fields.All(f=>headers.TryGetValue(f.Column,out var cell)&&cell.Value==f.Header))throw Stale();
        var expected=book.Rows.Where(x=>x.Key>=profile.DataStart).Select(x=>Key(fields.Select(f=>Canonical(f,x.Value.GetValueOrDefault(f.Column)?.Value)))).ToArray();
        if(expected.Length!=row.Int("RowCount"))throw Stale();
        return expected;
    }
    internal static async Task VerifyParsedAsync(SqlConnection c,TradeSourceProfile profile,int period,long release,ParsedTradeFile parsed,CancellationToken ct)
    {
        var expected=await ExpectedAsync(c,null,profile,period,release,ct);
        if(parsed.Rows.Any(r=>r.Kind!="DATA"||r.Line is null)||parsed.DataRows!=expected.Length)throw Mismatch();
        var actual=parsed.Rows.Select(r=>Key(profile.Fields.Take(22).Select(f=>Typed(f,r.Line![f.Property])))).ToArray();
        Match(expected,actual);
    }
    internal static async Task VerifyPersistedAsync(SqlConnection c,SqlTransaction tx,TradeSourceProfile profile,int period,long release,long batch,CancellationToken ct)
    {
        var expected=await ExpectedAsync(c,tx,profile,period,release,ct);
        var fields=profile.Fields.Take(22).ToArray();
        var columns=fields.Select(f=>f.Kind switch {TradeFieldKind.Number=>$"CONVERT(varchar(80),[{f.Property}])",TradeFieldKind.Date=>$"CONVERT(char(10),[{f.Property}],23)",TradeFieldKind.Boolean=>$"CASE [{f.Property}] WHEN 1 THEN 'TRUE' WHEN 0 THEN 'FALSE' END",_=>$"[{f.Property}]"});
        await using var cmd=c.Command($"SELECT {string.Join(",",columns)} FROM src.ExportLogisticsLine WHERE BatchId=@batch AND SourceCode=@source AND NULLIF(LTRIM(RTRIM(AwbNumber)),N'') IS NOT NULL AND NULLIF(LTRIM(RTRIM(ContractNumber)),N'') IS NOT NULL AND ContractDate IS NOT NULL AND NULLIF(LTRIM(RTRIM(DeclarationNumber)),N'') IS NOT NULL AND DeclarationDate IS NOT NULL AND DeclarationRate IS NOT NULL;",tx,("@batch",batch),("@source",profile.SourceCode));
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var actual=new List<string>();
        while(await reader.ReadAsync(ct))
        {
            if(actual.Count>=TradeSourceProfiles.MaxRows)throw Mismatch();
            actual.Add(Key(fields.Select((f,i)=>Canonical(f,reader.IsDBNull(i)?null:reader.GetString(i)))));
        }
        Match(expected,actual.ToArray());
    }
}
