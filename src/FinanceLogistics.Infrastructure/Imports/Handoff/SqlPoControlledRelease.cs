using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

public sealed record PoWarningControl(string Code,int Count);
public sealed record PoSiteReviewVersion(string SiteCode,int CurrentVersion,int ProposedVersion);
public sealed record PoTrustedReviewSnapshot(PoReleaseReview Review,string Method,IReadOnlyList<PoSiteControl> Sites,
    string WarningDigest,IReadOnlyList<PoWarningControl> Warnings,IReadOnlyList<PoSiteReviewVersion> Versions);
public sealed record PoPublishedSite(string SiteCode,string ReleaseId,int Version,string SourceBatchId,int Rows);
public sealed record PoPublishedRelease(string BatchId,string RequirementId,string ReviewId,string Action,IReadOnlyList<PoPublishedSite> Sites);

// Pilot development only. API validates the protected review token before invoking this server service.
// Never call ConfirmWithinAsync with an untrusted browser digest. The caller MUST own the whole transaction.
public sealed class SqlPoControlledRelease(PoDatabase database)
{
    private static PoImportFault Block(string code) => new(409,code,"Finance release blocked: "+code);
    public static string Digest(PoTrustedReviewSnapshot snapshot) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
    private static async Task GuardAsync(SqlConnection c, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd=c.Command("SELECT CASE WHEN DB_NAME() IN (N'FinanceLogistics_Dev_M1_Test',N'FinanceLogistics_Dev_M1_Portal_Test') AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1 THEN 1 ELSE 0 END;",tx);
        if(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct))!=1) throw Block("PO_RELEASE_TEST_DATABASE_REQUIRED");
    }
    private static async Task SetupAsync(SqlConnection c,CancellationToken ct)
    {
        await GuardAsync(c,null,ct);
        await using var cmd=c.Command("""
            SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON;
            SET CONCAT_NULL_YIELDS_NULL ON; SET QUOTED_IDENTIFIER ON; SET NUMERIC_ROUNDABORT OFF;
            SET XACT_ABORT ON; SET LOCK_TIMEOUT 10000;
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }
    public async Task<PoTrustedReviewSnapshot> PreviewAsync(long batchId,long actorId,CancellationToken ct)
    {
        await using var c=await database.OpenAsync(ct); await SetupAsync(c,ct);
        await PoSql.RequireFinanceAsync(c,null,actorId,ct);
        var b=await SqlPoImportService.BatchAsync(c,batchId,ct);
        await using var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var snapshot=await PreviewWithinAsync(c,tx,b.Int("PeriodId"),b.Long("RequirementId"),batchId,actorId,ct);
        await tx.CommitAsync(ct); return snapshot;
    }
    public async Task<PoPublishedRelease> ConfirmAsync(long batchId,long actorId,string expectedDigest,
        DateTimeOffset expiresAt,TimeProvider clock,PoReleaseAcknowledgement ack,bool acceptWarnings,Guid correlation,CancellationToken ct)
    {
        await using var c=await database.OpenAsync(ct); await SetupAsync(c,ct);
        await PoSql.RequireFinanceAsync(c,null,actorId,ct);
        var b=await SqlPoImportService.BatchAsync(c,batchId,ct);
        await using var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        try
        {
            var result=await ConfirmWithinAsync(c,tx,b.Int("PeriodId"),b.Long("RequirementId"),batchId,actorId,expectedDigest,expiresAt,clock,ack,acceptWarnings,correlation,ct);
            await tx.CommitAsync(ct); return result;
        }
        catch
        {
            if(tx.Connection is not null) await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
    public static async Task<PoTrustedReviewSnapshot> PreviewWithinAsync(SqlConnection c,SqlTransaction tx,int periodId,long requirementId,long batchId,long actorId,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        if(c.State!=ConnectionState.Open||tx.Connection!=c||tx.IsolationLevel!=IsolationLevel.Serializable)
            throw new InvalidOperationException("Serializable transaction required.");
        await GuardAsync(c,tx,ct);
        var review=await SqlPoReleaseWriter.PreviewAsync(c,tx,periodId,requirementId,batchId,actorId,ct);
        // The requirement and period are already locked by the writer preview.
        // Do not publish an older READY batch after a newer upload has arrived.
        await using(var latest=c.Command("SELECT TOP(1) BatchId FROM ingest.ImportBatch WITH(UPDLOCK,HOLDLOCK) WHERE RequirementId=@req AND SourceCode='PO_UPDATED' ORDER BY VersionNo DESC;",tx,("@req",requirementId)))
            if(Convert.ToInt64(await latest.ExecuteScalarAsync(ct))!=batchId) throw Block("PO_RELEASE_NEWER_UPLOAD_EXISTS");
        // Validate job success server-side, not just UI. READY implies the worker can no longer modify rows.
        await using(var job=c.Command("SELECT COUNT(*) FROM ops.ProcessingJob WHERE IdempotencyKey=CONCAT('po-validate:',@batch) AND JobType='PO_VALIDATE' AND Status='SUCCEEDED';",tx,("@batch",batchId)))
            if(Convert.ToInt32(await job.ExecuteScalarAsync(ct))!=1) throw Block("PO_RELEASE_JOB_NOT_SUCCEEDED");
        var rows=await SqlPoHandoffReader.ReadRowsAsync(c,tx,batchId,ct);
        await using var warnings=c.Command("""
            SELECT (SELECT COUNT(*) FROM ingest.ImportIssue WHERE BatchId=@batch AND Severity='WARNING') AS WarningCount,
                CONVERT(varchar(64),HASHBYTES('SHA2_256',COALESCE((SELECT IssueId,RawRowId,IssueCode,ColumnName,Message
                FROM ingest.ImportIssue WHERE BatchId=@batch AND Severity='WARNING' ORDER BY IssueId FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]')),2) AS WarningDigest;
            """,tx,("@batch",batchId));
        var w=(await warnings.RowsAsync(ct)).Single();
        if(w.Int("WarningCount")!=review.WarningCount || w.Text("WarningDigest").Length!=64) throw Block("PO_RELEASE_WARNING_COUNT_MISMATCH");
        await using var grouped=c.Command("SELECT IssueCode,COUNT(*) AS Total FROM ingest.ImportIssue WHERE BatchId=@batch AND Severity='WARNING' GROUP BY IssueCode ORDER BY IssueCode;",tx,("@batch",batchId));
        var groups=(await grouped.RowsAsync(ct)).Select(x=>new PoWarningControl(x.Text("IssueCode"),x.Int("Total"))).ToArray();
        await using var versions=c.Command("SELECT SiteCode,MAX(SiteVersion) AS Version FROM ingest.PoSiteRelease WHERE PeriodId=@period GROUP BY SiteCode;",tx,("@period",periodId));
        var bySite=(await versions.RowsAsync(ct)).ToDictionary(x=>x.Text("SiteCode"),x=>x.Int("Version"),StringComparer.Ordinal);
        var siteVersions=new[]{review.Site1000,review.Site6000}.Select(x=>{
            var old=bySite.GetValueOrDefault(x.SiteCode);
            if(x.RequiresRelease&&old==int.MaxValue) throw Block("PO_RELEASE_VERSION_EXHAUSTED");
            return new PoSiteReviewVersion(x.SiteCode,old,old+(x.RequiresRelease?1:0));
        }).ToArray();
        var snapshot=new PoTrustedReviewSnapshot(review,PoReviewControls.Method,PoReviewControls.Build(rows),w.Text("WarningDigest"),groups,siteVersions);
        if(Evidence(snapshot,Digest(snapshot),DateTimeOffset.UtcNow.AddMinutes(15)).Length>65536) throw Block("PO_RELEASE_TOTALS_EVIDENCE_TOO_LARGE");
        return snapshot;
    }
    private static string Evidence(PoTrustedReviewSnapshot snapshot,string digest,DateTimeOffset expiresAt) =>
        JsonSerializer.Serialize(new{snapshot.Method,SnapshotDigest=digest,ReviewExpiresAtUtc=expiresAt,
            snapshot.Sites,snapshot.WarningDigest,snapshot.Warnings,snapshot.Versions,DiagnosticOnly=true});
    public static async Task<PoPublishedRelease> ConfirmWithinAsync(SqlConnection c,SqlTransaction tx,int periodId,long requirementId,long batchId,long actorId,
        string expectedDigest,DateTimeOffset expiresAt,TimeProvider clock,PoReleaseAcknowledgement ack,bool acceptWarnings,Guid correlation,CancellationToken ct=default)
    {
        if(clock.GetUtcNow()>=expiresAt) throw Block("PO_RELEASE_REVIEW_EXPIRED");
        var snapshot=await PreviewWithinAsync(c,tx,periodId,requirementId,batchId,actorId,ct);
        var digest=Digest(snapshot);
        if(!string.Equals(digest,expectedDigest,StringComparison.Ordinal)) throw Block("PO_RELEASE_REVIEW_STALE");
        if(clock.GetUtcNow()>=expiresAt) throw Block("PO_RELEASE_REVIEW_EXPIRED");
        var evidence=Evidence(snapshot,digest,expiresAt);
        var written=await SqlPoReleaseWriter.WriteAsync(c,tx,periodId,requirementId,batchId,actorId,snapshot.Review,ack,acceptWarnings,evidence,ct);
        if(clock.GetUtcNow()>=expiresAt) throw Block("PO_RELEASE_REVIEW_EXPIRED");
        // Verify affected row counts; same transaction covers review, releases, publication and audit.
        await using var promote=c.Command("""
            UPDATE ingest.ImportBatch SET Status='COMMITTED',CommittedByUserId=@actor,CommittedAtUtc=SYSUTCDATETIME()
              WHERE BatchId=@batch AND RequirementId=@req AND SourceCode='PO_UPDATED' AND Status='READY' AND RowVersion=@cv;
            IF @@ROWCOUNT<>1 THROW 51400,'Candidate changed during release.',1;
            UPDATE ingest.SubmissionRequirement SET ActiveBatchId=@batch WHERE RequirementId=@req AND RowVersion=@rv;
            IF @@ROWCOUNT<>1 THROW 51401,'Requirement changed during release.',1;
            UPDATE cfg.ReportingPeriod SET DataRevision=DataRevision+1 WHERE PeriodId=@period AND Status='OPEN';
            IF @@ROWCOUNT<>1 THROW 51402,'Period changed during release.',1;
            """,tx,("@actor",actorId),("@batch",batchId),("@req",requirementId),("@period",periodId),
            ("@cv",Convert.FromHexString(snapshot.Review.CandidateVersion)),("@rv",Convert.FromHexString(snapshot.Review.RequirementVersion)));
        await promote.ExecuteNonQueryAsync(ct);
        var sites=written.Sites.Select(x=>new PoPublishedSite(x.Content.SiteCode,PoProfile.Id(x.ReleaseId),x.SiteVersion,PoProfile.Id(x.SourceBatchId),x.Content.RowCount)).ToArray();
        await PoSql.AuditAsync(c,tx,actorId,"PO_CONTROLLED_RELEASE",batchId,correlation,
            new{activeBatchId=snapshot.Review.ActiveBatchId?.ToString(System.Globalization.CultureInfo.InvariantCulture)},
            new{activeBatchId=PoProfile.Id(batchId),reviewId=PoProfile.Id(written.ReviewId),written.Action,sites,reviewDigest=digest,acceptWarnings,warningCount=snapshot.Review.WarningCount},ct);
        var verified=await SqlPoReleaseRepository.ReadCurrentAsync(c,tx,periodId,requirementId,ct);
        if(verified.ActiveBatchId!=batchId||!verified.Sites.Select(x=>x.ReleaseId).SequenceEqual(written.Sites.Select(x=>x.ReleaseId)))
            throw Block("PO_RELEASE_PUBLICATION_INVALID");
        if(clock.GetUtcNow()>=expiresAt) throw Block("PO_RELEASE_REVIEW_EXPIRED");
        return new(PoProfile.Id(batchId),PoProfile.Id(requirementId),PoProfile.Id(written.ReviewId),written.Action,sites);
    }
}
