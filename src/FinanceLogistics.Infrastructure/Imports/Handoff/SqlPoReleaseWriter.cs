using System.Data;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

public sealed record PoReleaseWriteResult(long ReviewId, string Action, IReadOnlyList<PoStoredSiteRelease> Sites);

// Server-only building block. Not an API DTO or publication service. A future trusted review service
// must authenticate the review identity and bind its control totals to the displayed preview.
// Caller owns Serializable transaction, MUST roll back the entire transaction on any exception,
// and MUST update the candidate, active pointer, period revision and audit before committing.
public static class SqlPoReleaseWriter
{
    private sealed record Prepared(PoReleaseFacts Facts, IReadOnlyList<PoUpdateLine> Rows,
        PoReleaseStorageSnapshot Current, IReadOnlyList<PoCurrentSiteRelease> Releases);
    private static PoImportFault Block(string code) => new(409, code, "PO release write blocked: " + code);

    private static async Task<Prepared> PrepareAsync(SqlConnection c, SqlTransaction tx, int periodId,
        long requirementId, long batchId, long actorId, bool acceptWarnings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (c.State != ConnectionState.Open || tx.Connection != c || tx.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("A caller-owned Serializable transaction is required.");
        if (periodId <= 0 || requirementId <= 0 || batchId <= 0 || actorId <= 0)
            throw Block("PO_RELEASE_CONTEXT_INVALID");
        // Existing lock order: period -> requirement -> authorization -> current/history -> candidate.
        var req = await SqlPoImportService.LockRequirementAsync(c, tx, requirementId, periodId, ct);
        await PoSql.RequireFinanceAsync(c, tx, actorId, ct);
        var current = await SqlPoReleaseRepository.ReadCurrentAsync(c, tx, periodId, requirementId, ct, allowLegacyBootstrap:true);
        await using var cmd = c.Command("""
            SELECT b.*,t.Status AS TemplateStatus,t.DefinitionJson,
                (SELECT COUNT(*) FROM ingest.ImportIssue i WHERE i.BatchId=b.BatchId AND i.Severity='ERROR') AS PersistedErrors
            FROM ingest.ImportBatch b WITH(UPDLOCK,HOLDLOCK)
            JOIN cfg.TemplateVersion t WITH(HOLDLOCK) ON t.TemplateVersionId=b.TemplateVersionId AND t.SourceCode=b.SourceCode
            WHERE b.BatchId=@batch AND b.RequirementId=@req AND b.SourceCode='PO_UPDATED';
            """,tx,("@batch",batchId),("@req",requirementId));
        var b = (await cmd.RowsAsync(ct)).SingleOrDefault() ?? throw Block("PO_RELEASE_CONTEXT_INVALID");
        if (b.Text("Status") != "READY" || b.Text("Kind") != "DATA" || b.Text("IngestionMode") != "SNAPSHOT" ||
            b["CommittedAtUtc"] is not null || b["CommittedByUserId"] is not null || b.Int("ErrorCount") != 0 || b.Int("PersistedErrors") != 0)
            throw Block("PO_RELEASE_CANDIDATE_INVALID");
        await using var duplicate = c.Command("SELECT COUNT(*) FROM ingest.PoReleaseReview WHERE CandidateBatchId=@batch;",tx,("@batch",batchId));
        if (Convert.ToInt32(await duplicate.ExecuteScalarAsync(ct)) != 0) throw Block("PO_RELEASE_DUPLICATE_REVIEW");
        var end = DateOnly.FromDateTime(req.Date("EndDateExclusive"));
        var monthly = new PoHandoffBatchFacts(periodId,current.Start,end,"OPEN",requirementId,batchId,batchId,
            b.Text("Status"),b.Text("Kind"),b.Text("IngestionMode"),b.Int("TotalRows"),b.Int("ErrorCount"),
            b.Int("PersistedErrors"),false,b.Text("TemplateStatus"),b.Text("DefinitionJson"),b.Text("ParsingOptionsJson"),req.Text("PolicySnapshotJson"));
        PoHandoffReadPolicy.ValidateMonthly(monthly);
        var rows = await SqlPoHandoffReader.ReadRowsAsync(c,tx,batchId,ct);
        PoHandoffReadPolicy.ValidateRows(monthly,rows);
        // Verify actual workbook/parser roundtrip, not a caller-supplied boolean.
        try { _ = PoHandoffGenerator.Generate(periodId,batchId,current.Start,rows,ct); }
        catch (InvalidDataException) { throw Block("PO_RELEASE_ROUNDTRIP_INVALID"); }
        var confirmation = new ConfirmFacts(PeriodStatus.Open,BatchStatus.Ready,current.ActiveBatchId==batchId,true,
            b.Int("ErrorCount"),b.Int("WarningCount"),acceptWarnings,true,b.Int("TotalRows"),true);
        var facts = new PoReleaseFacts(actorId,true,requirementId,periodId,current.Start,batchId,current.ActiveBatchId,
            Convert.ToHexString(req.Bytes("RowVersion")),Convert.ToHexString(b.Bytes("RowVersion")),confirmation,rows.Count,0,true,true, current.ActiveBatchId is not null && current.Sites.Count==0);
        return new(facts,rows,current,current.Sites.Select(x=>new PoCurrentSiteRelease(x.ReleaseId,x.SourceBatchId,x.Content)).ToArray());
    }

    // Structural snapshot only. This is NOT a signed/one-time user review token.
    public static async Task<PoReleaseReview> PreviewAsync(SqlConnection c, SqlTransaction tx, int periodId,
        long requirementId, long batchId, long actorId, CancellationToken ct = default)
    {
        var p = await PrepareAsync(c,tx,periodId,requirementId,batchId,actorId,false,ct);
        return PoReleasePolicy.Preview(p.Facts,p.Rows,p.Releases,ct);
    }

    // reviewed and controlTotalsJson MUST come from the future trusted server review service, never
    // be model-bound directly from client input. JSON shape validation is not financial sign-off.
    public static async Task<PoReleaseWriteResult> WriteAsync(SqlConnection c, SqlTransaction tx, int periodId,
        long requirementId, long batchId, long actorId, PoReleaseReview reviewed,
        PoReleaseAcknowledgement acknowledgement, bool acceptWarnings, string controlTotalsJson, CancellationToken ct = default)
    {
        var p = await PrepareAsync(c,tx,periodId,requirementId,batchId,actorId,acceptWarnings,ct);
        var decision = PoReleasePolicy.Decide(p.Facts,p.Rows,p.Releases,reviewed,acknowledgement,ct);
        if (string.IsNullOrWhiteSpace(controlTotalsJson) || controlTotalsJson.Length > 65536) throw Block("PO_RELEASE_TOTALS_EVIDENCE_INVALID");
        try
        {
            using var doc = JsonDocument.Parse(controlTotalsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.EnumerateObject().Any())
                throw Block("PO_RELEASE_TOTALS_EVIDENCE_INVALID");
        }
        catch (JsonException) { throw Block("PO_RELEASE_TOTALS_EVIDENCE_INVALID"); }
        var content = PoHandoffReconciliation.FromFinance(periodId,p.Current.Start,batchId,p.Rows,ct);
        // All validation and version allocation before DML. Period lock serializes publication.
        var plan = new List<(PoSiteContent Content, PoStoredSiteRelease? Previous, int Version)>();
        foreach (var site in content)
        {
            var old = p.Current.Sites.SingleOrDefault(x=>x.Content.SiteCode==site.SiteCode);
            var impact = site.SiteCode=="1000" ? decision.Review.Site1000 : decision.Review.Site6000;
            if (impact.RequiresRelease)
            {
                if (old?.SiteVersion == int.MaxValue) throw Block("PO_RELEASE_VERSION_EXHAUSTED");
                plan.Add((site,old,old is null?1:old.SiteVersion+1));
            }
        }
        // The caller must roll back on failure. No commit, active pointer, audit or batch transition here.
        await using var insert = c.Command("""
            INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,
                RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,
                WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc)
            VALUES(@req,@period,'PO_UPDATED','FINANCE_SHARED',@batch,@previous,@actor,@rv,@cv,@action,1,1,1,@warnings,@accepted,@reason,@snapshot,@totals,SYSUTCDATETIME()); SELECT SCOPE_IDENTITY();
            """,tx,("@req",requirementId),("@period",periodId),("@batch",batchId),("@actor",actorId),
            ("@rv",Convert.FromHexString(p.Facts.RequirementVersion)),("@cv",Convert.FromHexString(p.Facts.CandidateVersion)),
            ("@action",decision.Action),("@warnings",decision.Review.WarningCount),("@accepted",acceptWarnings),
            ("@snapshot",JsonSerializer.Serialize(decision.Review)),("@totals",controlTotalsJson));
        insert.Parameters.Add(new SqlParameter("@previous",SqlDbType.BigInt){Value=(object?)p.Current.ActiveBatchId??DBNull.Value});
        insert.Parameters.Add(new SqlParameter("@reason",SqlDbType.NVarChar,1000){Value=(object?)decision.RevisionReason??DBNull.Value});
        var reviewId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct));
        if (reviewId<=0) throw Block("PO_RELEASE_WRITE_FAILED");
        var sites = p.Current.Sites.ToList();
        foreach (var item in plan)
        {
            await using var release = c.Command("""
                INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,
                    ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc)
                VALUES(@review,@period,@batch,@action,@site,@version,@previous,@previousVersion,@profile,@fingerprintVersion,@fingerprint,@rows,SYSUTCDATETIME()); SELECT SCOPE_IDENTITY();
                """,tx,("@review",reviewId),("@period",periodId),("@batch",batchId),("@action",decision.Action),
                ("@site",item.Content.SiteCode),("@version",item.Version),("@profile",item.Content.Profile),
                ("@fingerprintVersion",PoHandoffReconciliation.FingerprintVersion),("@fingerprint",Convert.FromHexString(item.Content.Fingerprint)),("@rows",item.Content.RowCount));
            release.Parameters.Add(new SqlParameter("@previous",SqlDbType.BigInt){Value=(object?)item.Previous?.ReleaseId??DBNull.Value});
            release.Parameters.Add(new SqlParameter("@previousVersion",SqlDbType.Int){Value=(object?)item.Previous?.SiteVersion??DBNull.Value});
            var id = Convert.ToInt64(await release.ExecuteScalarAsync(ct));
            if (id<=0) throw Block("PO_RELEASE_WRITE_FAILED");
            sites.RemoveAll(x=>x.Content.SiteCode==item.Content.SiteCode);
            sites.Add(new(id,batchId,item.Version,item.Content));
        }
        return new(reviewId,decision.Action,sites.OrderBy(x=>x.Content.SiteCode,StringComparer.Ordinal).ToList().AsReadOnly());
    }
}
