using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Infrastructure.LogisticsNk;

// Only the API supplies an implementation. The worker consumes the frozen server-owned
// context and verifies the same stored file and envelope; it has no Data Protection keys.
public interface INkWorkbookVerifier
{
    PoReleaseIdentity Verify(string token,int periodId,string site);
}
public sealed record NkVerifiedRelease(PoReleaseIdentity Identity,string TokenSha256,string FileSha256);
public static class NkControlledBinding
{
    private static PoImportFault Block(string code)=>new(409,code,"Controlled NK validation blocked: "+code+". Download the current Finance workbook again.");
    public static async Task GuardAsync(SqlConnection c,SqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=c.Command("SELECT CASE WHEN DB_NAME() IN (N'FinanceLogistics_Dev_M1_Test',N'FinanceLogistics_Dev_M1_Portal_Test') AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1 THEN 1 ELSE 0 END;",tx);
        if(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct))!=1)throw Block("NK_HANDOFF_TEST_DATABASE_REQUIRED");
    }
    public static async Task SetupAsync(SqlConnection c,CancellationToken ct)
    {
        await GuardAsync(c,null,ct);
        await using var cmd=c.Command("SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON; SET QUOTED_IDENTIFIER ON; SET NUMERIC_ROUNDABORT OFF; SET XACT_ABORT ON; SET LOCK_TIMEOUT 10000;");
        await cmd.ExecuteNonQueryAsync(ct);
    }
    public static async Task<byte[]> ReadBytesAsync(Stream stream,CancellationToken ct)
    {
        using var buffer=new MemoryStream();var block=new byte[81920];int n;
        while((n=await stream.ReadAsync(block.AsMemory(),ct))!=0){if(buffer.Length+n>NkSourceProfiles.MaxBytes)throw Block("NK_HANDOFF_FILE_TOO_LARGE");buffer.Write(block,0,n);}
        return buffer.ToArray();
    }
    private static string Hex(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static string TokenHash(string token)=>Hex(Encoding.ASCII.GetBytes(token));
    public static NkVerifiedRelease VerifyUpload(byte[] bytes,byte[] expectedHash,int periodId,NkSourceProfile profile,INkWorkbookVerifier? verifier)
    {
        if(!profile.IsR1Layout||verifier is null)throw Block("NK_HANDOFF_REQUIRED");
        if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),expectedHash))throw Block("SOURCE_HASH_MISMATCH");
        try
        {
            var token=PoReleaseWorkbookMetadata.Read(bytes);
            var identity=verifier.Verify(token,periodId,profile.SiteCode);
            if(identity.PeriodId!=periodId||identity.SiteCode!=profile.SiteCode||identity.Profile!=profile.Code)throw Block("NK_HANDOFF_CONTEXT_INVALID");
            return new(identity,TokenHash(token),Convert.ToHexString(expectedHash));
        }
        catch(InvalidDataException){throw Block("NK_HANDOFF_METADATA_INVALID");}
    }
    public static NkVerifiedRelease ReadFrozen(string options,byte[] bytes,byte[] expectedHash)
    {
        try
        {
            using var doc=JsonDocument.Parse(options);
            var context=doc.RootElement.GetProperty("verifiedRelease").Deserialize<NkVerifiedRelease>(PoProfile.Json)??throw new InvalidDataException();
            if(context.Identity is null||context.FileSha256!=Convert.ToHexString(expectedHash)||context.FileSha256!=Hex(bytes)||context.TokenSha256!=TokenHash(PoReleaseWorkbookMetadata.Read(bytes)))throw new InvalidDataException();
            return context;
        }
        catch(Exception e) when(e is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {throw Block("NK_HANDOFF_METADATA_INVALID");}
    }
    public static async Task LockPeriodAsync(SqlConnection c,SqlTransaction tx,int periodId,CancellationToken ct)
    {
        if(tx.Connection!=c||tx.IsolationLevel!=IsolationLevel.Serializable)throw new InvalidOperationException("Serializable transaction required.");
        await GuardAsync(c,tx,ct);
        await using var cmd=c.Command("SELECT PeriodId FROM cfg.ReportingPeriod WITH(UPDLOCK,HOLDLOCK) WHERE PeriodId=@p;",tx,("@p",periodId));
        if(await cmd.ExecuteScalarAsync(ct) is null)throw Block("NK_HANDOFF_CONTEXT_INVALID");
    }
    public static async Task<PoSiteContent> RequireCurrentAsync(SqlConnection c,SqlTransaction tx,PoReleaseIdentity identity,int periodId,NkSourceProfile profile,CancellationToken ct)
    {
        await LockPeriodAsync(c,tx,periodId,ct);
        if(!profile.IsR1Layout||identity.PeriodId!=periodId||identity.SiteCode!=profile.SiteCode||identity.Profile!=profile.Code)throw Block("NK_HANDOFF_CONTEXT_INVALID");
        await using var req=c.Command("SELECT RequirementId FROM ingest.SubmissionRequirement WITH(UPDLOCK,HOLDLOCK) WHERE PeriodId=@p AND SourceCode='PO_UPDATED' AND ScopeCode='FINANCE_SHARED';",tx,("@p",periodId));
        if(await req.ExecuteScalarAsync(ct) is not long id)throw Block("NK_HANDOFF_NOT_RELEASED");
        var snapshot=await SqlPoReleaseRepository.ReadCurrentAsync(c,tx,periodId,id,ct);
        var release=snapshot.Sites.SingleOrDefault(x=>x.Content.SiteCode==profile.SiteCode);
        if(release is null||release.Content.RowCount==0)throw Block("NK_HANDOFF_NOT_RELEASED");
        var actual=new PoReleaseIdentity(release.ReleaseId,periodId,snapshot.Start,profile.SiteCode,release.SiteVersion,release.Content.Profile,PoHandoffReconciliation.FingerprintVersion,release.Content.Fingerprint,release.Content.RowCount);
        if(actual!=identity)throw Block("NK_HANDOFF_STALE");
        return release.Content;
    }
    public static void RequireParsed(PoSiteContent expected,NkSourceProfile profile,ParsedNkFile parsed,CancellationToken ct)
    {
        try
        {
            var actual=PoHandoffReconciliation.FromLogistics(expected.PeriodId,expected.Start,profile.SourceCode,profile.Code,parsed,ct);
            if(actual.Fingerprint!=expected.Fingerprint||!PoHandoffReconciliation.Compare(expected,actual,ct).Equal)throw Block("NK_HANDOFF_CONTENT_MISMATCH");
        }
        catch(InvalidDataException){throw Block("NK_HANDOFF_CONTENT_MISMATCH");}
    }
    // Verify actual SQL decimals as strings before conversion; never round high precision values.
    public static async Task RequirePersistedAsync(SqlConnection c,SqlTransaction tx,long batchId,NkSourceProfile profile,PoSiteContent expected,CancellationToken ct)
    {
        var fields=profile.Fields.OrderBy(f=>f.Column).Take(18).ToArray();
        var columns=string.Join(",",fields.Select(f=>f.Kind==NkFieldKind.Number?$"CONVERT(varchar(60),[{f.Property}]) AS [{f.Property}]":$"[{f.Property}]"));
        await using var cmd=c.Command($"SELECT TOP (10001) SourceCode,{columns} FROM src.LogisticsNkLine WHERE BatchId=@batch ORDER BY SourceLineId;",tx,("@batch",batchId));
        var parsed=new ParsedNkFile();
        try
        {
            foreach(var row in await cmd.RowsAsync(ct))
            {
                if(row.Text("SourceCode")!=profile.SourceCode)throw new InvalidDataException();
                var line=new Dictionary<string,object?>(StringComparer.Ordinal);
                foreach(var f in fields)line[f.Property]=f.Kind switch {NkFieldKind.Number=>PoHandoffReadPolicy.ExactDecimal(row.Maybe(f.Property)),NkFieldKind.Date=>row[f.Property] is DateTime d?DateOnly.FromDateTime(d):null,_=>row.Maybe(f.Property)};
                parsed.Rows.Add(new(parsed.Rows.Count+1,"SQL",[],"DATA",line));
            }
            RequireParsed(expected,profile,parsed,ct);
        }
        catch(Exception e) when(e is InvalidDataException or PoImportFault){throw Block("NK_HANDOFF_PERSISTED_MISMATCH");}
    }
    // Called within the same Serializable transaction that publishes the NK batch.
    // The period lock serializes this operation against Finance controlled release.
    public static async Task RequireConfirmBindingAsync(SqlConnection c,SqlTransaction tx,long batchId,long requirementId,int periodId,NkSourceProfile profile,string options,int totalRows,CancellationToken ct)
    {
        NkVerifiedRelease frozen;
        try
        {
            using var doc=JsonDocument.Parse(options);
            frozen=doc.RootElement.GetProperty("verifiedRelease").Deserialize<NkVerifiedRelease>(PoProfile.Json)??throw new InvalidDataException();
            if(frozen.Identity is null)throw new InvalidDataException();
        }
        catch(Exception e) when(e is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {throw Block("NK_HANDOFF_BINDING_REQUIRED");}
        var expected=await RequireCurrentAsync(c,tx,frozen.Identity,periodId,profile,ct);
        if(totalRows!=expected.RowCount)throw Block("NK_HANDOFF_BINDING_CONTEXT_INVALID");
        await using var binding=c.Command("""
            SELECT COUNT(*) FROM ingest.LogisticsHandoffBinding WITH(HOLDLOCK)
            WHERE LogisticsBatchId=@batch AND RequirementId=@req AND PeriodId=@period AND SourceCode=@source
              AND ScopeCode=@scope AND SiteCode=@site AND ReleaseId=@release AND ReconciledFingerprint=@hash AND [RowCount]=@rows;
            """,tx,("@batch",batchId),("@req",requirementId),("@period",periodId),("@source",profile.SourceCode),("@scope",profile.ScopeCode),
            ("@site",profile.SiteCode),("@release",frozen.Identity.ReleaseId),("@hash",Convert.FromHexString(expected.Fingerprint)),("@rows",totalRows));
        if(Convert.ToInt32(await binding.ExecuteScalarAsync(ct))!=1)throw Block("NK_HANDOFF_BINDING_REQUIRED");
        await RequirePersistedAsync(c,tx,batchId,profile,expected,ct);
    }
    // Caller owns transaction, period lock, job fence, and batch lock. No UPDATE or DELETE of binding.
    public static async Task InsertAsync(SqlConnection c,SqlTransaction tx,long batchId,long requirementId,NkSourceProfile profile,PoReleaseIdentity identity,CancellationToken ct)
    {
        var expected=await RequireCurrentAsync(c,tx,identity,identity.PeriodId,profile,ct);
        await RequirePersistedAsync(c,tx,batchId,profile,expected,ct);
        await using var cmd=c.Command("""
            INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc)
            SELECT b.BatchId,b.RequirementId,r.PeriodId,b.SourceCode,r.ScopeCode,@site,@release,@hash,@rows,SYSUTCDATETIME()
            FROM ingest.ImportBatch b JOIN ingest.SubmissionRequirement r ON r.RequirementId=b.RequirementId
            WHERE b.BatchId=@batch AND b.RequirementId=@req AND r.PeriodId=@period AND b.SourceCode=@source AND r.ScopeCode=@scope AND b.Status='VALIDATING' AND b.Kind='DATA' AND b.IngestionMode='SNAPSHOT';
            """,tx,("@batch",batchId),("@req",requirementId),("@period",identity.PeriodId),("@source",profile.SourceCode),("@scope",profile.ScopeCode),("@site",profile.SiteCode),("@release",identity.ReleaseId),("@hash",Convert.FromHexString(expected.Fingerprint)),("@rows",expected.RowCount));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1)throw Block("NK_HANDOFF_BINDING_CONTEXT_INVALID");
    }
}
