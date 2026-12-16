using System.Data;
using FinanceLogistics.Application.Imports;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

public sealed record PoStoredSiteRelease(long ReleaseId, long SourceBatchId, int SiteVersion, PoSiteContent Content);
public sealed record PoReleaseStorageSnapshot(int PeriodId, long RequirementId, DateOnly Start, long? ActiveBatchId,
    IReadOnlyList<PoStoredSiteRelease> Sites);

// Internal server read model only. Caller authorizes Finance, owns a Serializable transaction,
// and must keep it open through the subsequent decision/write. No commit, API DTO or publish here.
public static class SqlPoReleaseRepository
{
    private static PoImportFault Block(string code) => new(409, code, "PO release storage blocked: " + code);

    public static async Task<PoReleaseStorageSnapshot> ReadCurrentAsync(SqlConnection c, SqlTransaction tx,
        int periodId, long requirementId, CancellationToken ct = default, bool allowLegacyBootstrap=false)
    {
        ct.ThrowIfCancellationRequested();
        if (c.State != ConnectionState.Open || tx.Connection != c || tx.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("A caller-owned Serializable transaction is required.");
        if (periodId <= 0 || requirementId <= 0) throw Block("PO_RELEASE_CONTEXT_INVALID");
        // Same period -> requirement order as the existing Confirm stores. No separate connection.
        var req = await SqlPoImportService.LockRequirementAsync(c, tx, requirementId, periodId, ct);
        var start = DateOnly.FromDateTime(req.Date("StartDate"));
        var end = DateOnly.FromDateTime(req.Date("EndDateExclusive"));
        if (req.Text("PeriodStatus") != "OPEN") throw Block("HANDOFF_PERIOD_NOT_OPEN");
        if (start.Day != 1 || start == new DateOnly(9999,12,1) || end != start.AddMonths(1))
            throw Block("HANDOFF_PERIOD_INVALID");
        var active = req["ActiveBatchId"] as long?;
        await using var read = c.Command("""
            WITH Ranked AS (
                SELECT r.ReleaseId,r.SourceBatchId,r.SiteCode,r.SiteVersion,r.ProfileCode,r.FingerprintVersion,
                    r.ContentFingerprint,r.[RowCount],v.RequirementId,
                    ROW_NUMBER() OVER(PARTITION BY r.SiteCode ORDER BY r.SiteVersion DESC) AS rn
                FROM ingest.PoSiteRelease r JOIN ingest.PoReleaseReview v ON v.ReviewId=r.ReviewId
                WHERE r.PeriodId=@period
            ) SELECT * FROM Ranked WHERE rn=1 ORDER BY SiteCode;
            """,tx,("@period",periodId));
        var stored = await read.RowsAsync(ct);
        // Only count/check the active candidate, not deserialize any client JSON as trusted facts.
        await using var reviews = c.Command("""
            SELECT COUNT_BIG(*) AS ReviewCount,
                COUNT_BIG(CASE WHEN CandidateBatchId=@active THEN 1 END) AS ActiveReviews,
                MAX(ReviewId) AS LastReviewId, MAX(CASE WHEN CandidateBatchId=@active THEN ReviewId END) AS ActiveReviewId
            FROM ingest.PoReleaseReview WHERE RequirementId=@req AND PeriodId=@period;
            """,tx,("@req",requirementId),("@period",periodId));
        reviews.Parameters.Add(new SqlParameter("@active",SqlDbType.BigInt) {Value=(object?)active ?? DBNull.Value});
        var review = (await reviews.RowsAsync(ct)).Single();
        if (stored.Count == 0 && review.Long("ReviewCount") == 0)
        {
            if (active is not null)
            {
                // Only the writer may request this path. The migration authorizes the exact
                // historical pointer for two DEV months. Downloads still fail closed.
                if(!allowLegacyBootstrap)throw Block("PO_RELEASE_BOOTSTRAP_REQUIRED");
                await using var permitted=c.Command("""
                    SELECT COUNT(*) FROM ingest.SubmissionRequirement q
                    JOIN cfg.ReportingPeriod p ON p.PeriodId=q.PeriodId
                    JOIN ingest.ImportBatch b ON b.BatchId=q.ActiveBatchId AND b.RequirementId=q.RequirementId AND b.SourceCode='PO_UPDATED'
                    WHERE DB_NAME()=N'FinanceLogistics_Dev_M1_Portal_Test' AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1
                    AND q.RequirementId=@req AND q.PeriodId=@period AND q.ActiveBatchId=@active
                    AND p.PeriodCode IN('2026-07','2026-10') AND b.Status='COMMITTED' AND b.Kind='DATA'
                    AND JSON_VALUE(q.PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF'
                    AND TRY_CONVERT(bigint,JSON_VALUE(q.PolicySnapshotJson,'$.legacyBootstrapActiveBatchId'))=@active;
                    """,tx,("@req",requirementId),("@period",periodId),("@active",active.Value));
                if(Convert.ToInt32(await permitted.ExecuteScalarAsync(ct))!=1)throw Block("PO_RELEASE_BOOTSTRAP_REQUIRED");
            }
            return new(periodId, requirementId, start, active, Array.Empty<PoStoredSiteRelease>());
        }
        if (active is null || review.Long("ActiveReviews") != 1 || review.Long("LastReviewId") != review.Long("ActiveReviewId") || stored.Count != 2 ||
            stored[0].Text("SiteCode") != "1000" || stored[1].Text("SiteCode") != "6000" ||
            stored.Any(x => x.Long("RequirementId") != requirementId))
            throw Block("PO_RELEASE_HISTORY_INVALID");

        var cache = new Dictionary<long,IReadOnlyList<PoSiteContent>>();
        async Task<IReadOnlyList<PoSiteContent>> Content(long batchId)
        {
            if (cache.TryGetValue(batchId,out var hit)) return hit;
            await using var meta = c.Command("""
                SELECT b.BatchId,b.Status,b.Kind,b.IngestionMode,b.TotalRows,b.ErrorCount,b.CommittedAtUtc,
                    b.ParsingOptionsJson,t.Status AS TemplateStatus,t.DefinitionJson,
                    (SELECT COUNT(*) FROM ingest.ImportIssue i WHERE i.BatchId=b.BatchId AND i.Severity='ERROR') AS PersistedErrors
                FROM ingest.ImportBatch b JOIN cfg.TemplateVersion t ON t.TemplateVersionId=b.TemplateVersionId AND t.SourceCode=b.SourceCode
                WHERE b.BatchId=@batch AND b.RequirementId=@req AND b.SourceCode='PO_UPDATED';
                """,tx,("@batch",batchId),("@req",requirementId));
            var m = (await meta.RowsAsync(ct)).SingleOrDefault() ?? throw Block("PO_RELEASE_HISTORY_INVALID");
            // Conservative R1: even historical source batches must satisfy the current monthly profile/policy.
            // Retired templates or changed requirement policy fail closed until a history policy is approved.
            var f = new PoHandoffBatchFacts(periodId,start,end,"OPEN",requirementId,batchId,m.Long("BatchId"),
                m.Text("Status"),m.Text("Kind"),m.Text("IngestionMode"),m.Int("TotalRows"),m.Int("ErrorCount"),
                m.Int("PersistedErrors"),m["CommittedAtUtc"] is DateTime,m.Text("TemplateStatus"),m.Text("DefinitionJson"),
                m.Text("ParsingOptionsJson"),req.Text("PolicySnapshotJson"));
            PoHandoffReadPolicy.Validate(f);
            var rows = await SqlPoHandoffReader.ReadRowsAsync(c,tx,batchId,ct);
            PoHandoffReadPolicy.ValidateRows(f,rows);
            var content = PoHandoffReconciliation.FromFinance(periodId,start,batchId,rows,ct);
            cache.Add(batchId,content);
            return content;
        }
        var activeContent = await Content(active.Value);
        var sites = new List<PoStoredSiteRelease>(2);
        foreach (var r in stored)
        {
            ct.ThrowIfCancellationRequested();
            var site = r.Text("SiteCode");
            var source = r.Long("SourceBatchId");
            var content = (await Content(source)).Single(x=>x.SiteCode==site);
            if (r.Long("ReleaseId") <= 0 || r.Int("SiteVersion") <= 0 ||
                r.Text("ProfileCode") != content.Profile || r.Text("FingerprintVersion") != PoHandoffReconciliation.FingerprintVersion ||
                r.Int("RowCount") != content.RowCount || !r.Bytes("ContentFingerprint").SequenceEqual(Convert.FromHexString(content.Fingerprint)))
                throw Block("PO_RELEASE_STORED_CONTENT_MISMATCH");
            var current = activeContent.Single(x=>x.SiteCode==site);
            if (!PoHandoffReconciliation.Compare(content,current,ct).Equal || content.Fingerprint != current.Fingerprint)
                throw Block("PO_RELEASE_ACTIVE_CONTENT_MISMATCH");
            sites.Add(new(r.Long("ReleaseId"),source,r.Int("SiteVersion"),content));
        }
        return new(periodId,requirementId,start,active,sites.AsReadOnly());
    }
}
