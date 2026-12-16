using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Application.Imports;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

// Internal facts reconstructed by trusted server code; never deserialize these from a request.
// Row versions are canonical opaque strings from persisted SQL rowversion values.
public sealed record PoReleaseFacts(long ActorId, bool FinanceAuthorized, long RequirementId, long PeriodId, DateOnly Start,
    long CandidateBatchId, long? ActiveBatchId, string RequirementVersion, string CandidateVersion,
    ConfirmFacts Confirmation, int TypedRows, int PersistedErrors, bool MonthlyProfileValidated,
    bool HandoffRoundTripValidated, bool LegacyBootstrapAllowed=false);
public sealed record PoCurrentSiteRelease(long ReleaseId, long SourceBatchId, PoSiteContent Content);
public sealed record PoSiteReleaseImpact(string SiteCode, long? CurrentReleaseId, long? CurrentSourceBatchId,
    string? CurrentFingerprint, string ProposedFingerprint, int CurrentRows, int ProposedRows,
    int MatchedRows, int RemovedRows, int AddedRows, bool RequiresRelease);
// Structural review identity: no browser-supplied trust, no signature or persisted token yet.
public sealed record PoReleaseReview(long ActorId, long RequirementId, long CandidateBatchId,
    long? ActiveBatchId, string RequirementVersion, string CandidateVersion, long PeriodId,
    DateOnly Start, int WarningCount, string FingerprintVersion, PoSiteReleaseImpact Site1000,
    PoSiteReleaseImpact Site6000)
{
    public bool FirstRelease => Site1000.CurrentReleaseId is null;
    public bool Changed => Site1000.RequiresRelease || Site6000.RequiresRelease;
    public bool LegacyBootstrap => FirstRelease && ActiveBatchId is not null;
    public bool RequiresReason => (LegacyBootstrap || !FirstRelease) && Changed;
}
public sealed record PoReleaseAcknowledgement(bool PeriodAndCompleteness, bool ControlTotals,
    bool WarningsAndRelease, string? RevisionReason);
public sealed record PoReleaseDecision(PoReleaseReview Review, string Action, string? RevisionReason);

// Pure policy. Caller must load authorized facts and content from trusted storage, persist the review,
// recompute under the same transaction/locks as confirmation, and save releases/audit atomically.
public static class PoReleasePolicy
{
    private static PoImportFault Block(string code) => new(409, code, "PO release blocked: " + code);
    public const int MaxReasonLength = 1000;
    public static PoReleaseReview Preview(PoReleaseFacts f, IReadOnlyList<PoUpdateLine> candidateRows,
        IReadOnlyList<PoCurrentSiteRelease> current, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!f.FinanceAuthorized || f.ActorId <= 0)
            throw new PoImportFault(403, "PO_RELEASE_FORBIDDEN", "Finance confirmation permission required.");
        if (f.RequirementId <= 0 || f.CandidateBatchId <= 0 || f.ActiveBatchId is <= 0 ||
            f.ActiveBatchId == f.CandidateBatchId || string.IsNullOrWhiteSpace(f.RequirementVersion) ||
            string.IsNullOrWhiteSpace(f.CandidateVersion) || f.Confirmation.IsCurrent)
            throw Block("PO_RELEASE_CONTEXT_INVALID");
        // Existing ConfirmPolicy remains authoritative. Preview can show warnings before acknowledgement.
        if (f.Confirmation.WarningCount < 0 || f.Confirmation.ErrorCount < 0)
            throw Block("PO_RELEASE_CONTEXT_INVALID");
        var evaluation = ConfirmPolicy.Evaluate(f.Confirmation with { WarningsAccepted = true });
        if (evaluation.Decision != ConfirmDecision.Apply)
            throw Block(evaluation.ErrorCode ?? "PO_RELEASE_CONTEXT_INVALID");
        if (!f.MonthlyProfileValidated || !f.HandoffRoundTripValidated || f.PersistedErrors != 0 ||
            f.TypedRows != f.Confirmation.TotalRows || f.TypedRows > PoProfile.MaxRows)
            throw Block("PO_RELEASE_VALIDATION_INVALID");
        if (candidateRows is null || current is null || current.Count is not (0 or 2))
            throw Block("PO_RELEASE_CONTENT_INVALID");
        IReadOnlyList<PoSiteContent> proposed;
        try { proposed = PoHandoffReconciliation.FromFinance(f.PeriodId, f.Start, f.CandidateBatchId, candidateRows, ct); }
        catch (InvalidDataException) { throw Block("PO_RELEASE_CONTENT_INVALID"); }
        var a = proposed.SingleOrDefault(x => x.SiteCode == "1000");
        var b = proposed.SingleOrDefault(x => x.SiteCode == "6000");
        if (a is null || b is null || a.PeriodId != b.PeriodId || a.Start != b.Start ||
            a.RowCount + b.RowCount != f.TypedRows)
            throw Block("PO_RELEASE_CONTENT_INVALID");
        if (current.Count == 2 && (f.ActiveBatchId is null || current.Any(x => x.ReleaseId <= 0 || x.SourceBatchId <= 0) ||
            current[0].ReleaseId == current[1].ReleaseId || current.Count(x => x.Content.SiteCode == "1000") != 1 ||
            current.Count(x => x.Content.SiteCode == "6000") != 1))
            throw Block("PO_RELEASE_HISTORY_INVALID");
        // An existing active legacy PO without release history needs an explicit bootstrap policy,
        // not an implicit first release that bypasses revision review.
        if (current.Count == 0 && f.ActiveBatchId is not null && !f.LegacyBootstrapAllowed) throw Block("PO_RELEASE_BOOTSTRAP_REQUIRED");
        PoSiteReleaseImpact Impact(PoSiteContent p)
        {
            var old = current.SingleOrDefault(x => x.Content.SiteCode == p.SiteCode);
            if (old is null) return new(p.SiteCode, null, null, null, p.Fingerprint, 0, p.RowCount, 0, 0, p.RowCount, true);
            if (old.Content.PeriodId != p.PeriodId || old.Content.Start != p.Start || old.Content.Profile != p.Profile)
                throw Block("PO_RELEASE_HISTORY_INVALID");
            var diff = PoHandoffReconciliation.Compare(old.Content, p, ct);
            if (diff.Equal != (old.Content.Fingerprint == p.Fingerprint)) throw Block("PO_RELEASE_FINGERPRINT_MISMATCH");
            return new(p.SiteCode, old.ReleaseId, old.SourceBatchId, old.Content.Fingerprint, p.Fingerprint,
                old.Content.RowCount, p.RowCount, diff.MatchedRows, diff.MissingRows, diff.ExtraRows, !diff.Equal);
        }
        return new(f.ActorId, f.RequirementId, f.CandidateBatchId, f.ActiveBatchId, f.RequirementVersion,
            f.CandidateVersion, a.PeriodId, a.Start, f.Confirmation.WarningCount,
            PoHandoffReconciliation.FingerprintVersion, Impact(a), Impact(b));
    }
    public static PoReleaseDecision Decide(PoReleaseFacts f, IReadOnlyList<PoUpdateLine> candidateRows,
        IReadOnlyList<PoCurrentSiteRelease> current, PoReleaseReview reviewed,
        PoReleaseAcknowledgement acknowledgement, CancellationToken ct = default)
    {
        var latest = Preview(f, candidateRows, current, ct);
        if (reviewed != latest) throw Block("PO_RELEASE_REVIEW_STALE");
        if (acknowledgement is null || !acknowledgement.PeriodAndCompleteness || !acknowledgement.ControlTotals ||
            !acknowledgement.WarningsAndRelease) throw Block("PO_RELEASE_REVIEW_REQUIRED");
        if (f.Confirmation.WarningCount > 0 && !f.Confirmation.WarningsAccepted) throw Block("WARNINGS_NOT_ACCEPTED");
        var reason = acknowledgement.RevisionReason?.Trim();
        if (latest.RequiresReason && string.IsNullOrWhiteSpace(reason)) throw Block("PO_RELEASE_REASON_REQUIRED");
        if (reason is { Length: > MaxReasonLength } || (reason is not null && reason.Any(char.IsControl)))
            throw Block("PO_RELEASE_REASON_INVALID");
        return new(latest, latest.LegacyBootstrap ? "LEGACY_BOOTSTRAP" : latest.FirstRelease ? "FIRST_RELEASE" : latest.Changed ? "REVISION" : "NO_CHANGE",
            latest.RequiresReason ? reason : null);
    }
}
