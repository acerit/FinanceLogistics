import { canConfirm } from './po-ui-rules.mjs';
export function canReview(batch, stale = false) {
  return canConfirm(batch, true, stale) && batch.profile === 'PO_FINANCE_XLSX_V2_PRODUCT_LINE'
    && batch.periodMode === 'SELECTED_MONTH' && typeof batch.batchId === 'string' && typeof batch.requirementId === 'string';
}
export function reviewMatches(batch, review, now = Date.now()) {
  return Boolean(canReview(batch) && review && review.batchId === batch.batchId
    && review.requirementId === batch.requirementId && review.warningCount === batch.warningCount
    && review.diagnosticOnly === true && review.method === 'PO-RAW-LINE-CONTROLS-V1'
    && typeof review.reviewToken === 'string' && review.reviewToken.length > 0 && review.reviewToken.length <= 8192
    && Number.isFinite(Date.parse(review.expiresAtUtc)) && Date.parse(review.expiresAtUtc) > now
    && typeof review.requiresReason === 'boolean' && typeof review.firstRelease === 'boolean'
    && Array.isArray(review.impact) && review.impact.length === 2 && review.impact[0].siteCode === '1000' && review.impact[1].siteCode === '6000'
    && review.impact.reduce((sum,x)=>sum+x.proposedRows,0) === batch.totalRows
    && Array.isArray(review.controls) && review.controls.length === 2 && review.controls[0].siteCode === '1000' && review.controls[1].siteCode === '6000'
    && review.controls.every((x,i)=>x.rows===review.impact[i].proposedRows && Array.isArray(x.currencies))
    && Array.isArray(review.warnings) && review.warnings.reduce((sum,x)=>sum+x.count,0) === review.warningCount);
}
export function releaseBody(batch, review, ack, stale = false, now = Date.now()) {
  if (stale || !reviewMatches(batch, review, now) || !ack || !ack.periodAndCompleteness || !ack.controlTotals || !ack.warningsAndRelease
      || (review.warningCount > 0 && !ack.acceptWarnings)) return null;
  const reason = (ack.revisionReason || '').trim();
  if ((review.requiresReason && !reason) || reason.length > 1000 || /[\u0000-\u001f\u007f-\u009f]/u.test(reason)) return null;
  return { reviewToken: review.reviewToken, periodAndCompleteness: true, controlTotals: true,
    warningsAndRelease: true, acceptWarnings: Boolean(ack.acceptWarnings), revisionReason: review.requiresReason ? reason : null };
}
