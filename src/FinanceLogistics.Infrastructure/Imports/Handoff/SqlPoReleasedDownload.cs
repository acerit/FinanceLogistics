using System.Data;
using FinanceLogistics.Application.Imports;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

// The API must authorize the requested site before calling this service. The returned
// workbook is derived from the site's own historical release, never an unreviewed batch.
public sealed record PoReleaseIdentity(long ReleaseId, int PeriodId, DateOnly Start, string SiteCode,
    int Version, string Profile, string FingerprintVersion, string Fingerprint, int RowCount);
public sealed record PoReleasedWorkbook(PoReleaseIdentity Identity, PoHandoffFile File);

public sealed class SqlPoReleasedDownload(PoDatabase database)
{
    public async Task<PoReleasedWorkbook> ReadAsync(string site, int periodId, CancellationToken ct = default)
    {
        await using var c = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var result = await ReadWithinAsync(c, tx, site, periodId, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public static async Task<PoReleasedWorkbook> ReadWithinAsync(SqlConnection c, SqlTransaction tx,
        string site, int periodId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (c.State != ConnectionState.Open || tx.Connection != c || tx.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Caller-owned Serializable transaction required.");
        if (site is not ("1000" or "6000") || periodId <= 0) throw Block("HANDOFF_RELEASE_CONTEXT_INVALID");
        // Development only until deployment configuration and runtime isolation are approved.
        await using (var guard = c.Command("SELECT CASE WHEN DB_NAME() IN (N'FinanceLogistics_Dev_M1_Test',N'FinanceLogistics_Dev_M1_Portal_Test') AND ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)=1 THEN 1 ELSE 0 END;",tx))
            if (Convert.ToInt32(await guard.ExecuteScalarAsync(ct)) != 1) throw Block("HANDOFF_TEST_DATABASE_REQUIRED");
        // Match Finance release lock order: period first, then PO requirement. No writes.
        await using (var period = c.Command("SELECT PeriodId FROM cfg.ReportingPeriod WITH(UPDLOCK,HOLDLOCK) WHERE PeriodId=@p;",tx,("@p",periodId)))
            if (await period.ExecuteScalarAsync(ct) is null) throw new PoImportFault(404,"HANDOFF_PERIOD_NOT_FOUND","Reporting period not found.");
        await using var requirement = c.Command("SELECT RequirementId FROM ingest.SubmissionRequirement WITH(UPDLOCK,HOLDLOCK) WHERE PeriodId=@p AND SourceCode='PO_UPDATED' AND ScopeCode='FINANCE_SHARED';",tx,("@p",periodId));
        var req = await requirement.ExecuteScalarAsync(ct);
        if (req is not long requirementId) throw Block("HANDOFF_PO_NOT_CONFIRMED");
        var snapshot = await SqlPoReleaseRepository.ReadCurrentAsync(c,tx,periodId,requirementId,ct);
        var release = snapshot.Sites.SingleOrDefault(x=>x.Content.SiteCode==site) ?? throw Block("HANDOFF_PO_NOT_CONFIRMED");
        if (release.Content.RowCount==0) throw Block("HANDOFF_NO_SITE_ROWS");
        var rows = (await SqlPoHandoffReader.ReadRowsAsync(c,tx,release.SourceBatchId,ct))
            .Where(r=>string.Equals(r.SourceCodeText,site=="1000"?"AGBS":"CSS",StringComparison.OrdinalIgnoreCase)).ToArray();
        var actual = PoHandoffReconciliation.FromFinance(periodId,snapshot.Start,release.SourceBatchId,rows,ct).Single(x=>x.SiteCode==site);
        if (!PoHandoffReconciliation.Compare(release.Content,actual,ct).Equal || actual.Fingerprint!=release.Content.Fingerprint)
            throw Block("HANDOFF_RELEASE_CONTENT_MISMATCH");
        var result=PoHandoffGenerator.Generate(periodId,release.SourceBatchId,snapshot.Start,rows,ct);
        var file=result.Sites.Single(x=>x.SiteCode==site);
        if (file.Content is null || file.RowCount!=actual.RowCount || file.Profile!=actual.Profile || result.Sites.Any(x=>x.SiteCode!=site && x.Content is not null))
            throw Block("HANDOFF_RELEASE_CONTENT_MISMATCH");
        return new(new(release.ReleaseId,periodId,snapshot.Start,site,release.SiteVersion,actual.Profile,
            PoHandoffReconciliation.FingerprintVersion,actual.Fingerprint,actual.RowCount),file);
    }
    private static PoImportFault Block(string code)=>new(409,code,"PO release download blocked: "+code);
}
