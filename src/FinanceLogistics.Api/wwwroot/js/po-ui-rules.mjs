export function canConfirm(batch, warningsAccepted, stale = false) {
  return Boolean(batch && batch.status === 'READY' && batch.periodStatus === 'OPEN'
    && batch.totalRows > 0 && batch.errorCount === 0 && batch.jobStatus === 'SUCCEEDED'
    && (!batch.warningCount || warningsAccepted) && !stale);
}
export function needsPolling(batch) {
  return batch && ['RECEIVED', 'VALIDATING'].includes(batch.status)
    && !['FAILED', 'CANCELLED'].includes(batch.jobStatus);
}
export function headerKey(text) {
  const key = text.trim().replace(/^\uFEFF/, '').replace(/\s+/g, ' ').toUpperCase();
  return key === 'SOURCE' ? 'SOUCE' : key === 'INVOICE NO' ? 'INVOICE NO.' : key === 'PO CURR' ? 'PO CURRENCY' : key;
}
export function previewCells(row, headers, raw = false) {
  if (!raw && row.normalizedCells) return row.normalizedCells;
  return headers.map(header => row.rawCells.find(cell => headerKey(cell.header) === headerKey(header))?.text ?? null);
}

export function templatePresentation(template) {
  const productLine = template?.profile === 'PO_FINANCE_XLSX_V2_PRODUCT_LINE';
  const finance = productLine || template?.profile === 'PO_FINANCE_XLSX_V1';
  return {
    label: `${finance ? 'PO Finance XLSX' : 'DEV Practice Template'} · version ${template?.versionNo ?? ''}`,
    accept: finance ? '.xlsx' : '.csv,.xlsx,.xls',
    allowCsvDownload: Boolean(template) && !finance,
    hint: productLine
      ? 'Native Finance PO workbook: 18 columns, one PO update sheet, unmerged header row 1, data from row 2, selected month only. Product Line is optional; up to 10 MiB.'
      : finance
      ? 'Native Finance PO workbook: one PO update sheet, merged headers in rows 1–2, data from row 3, up to 10 MiB. Preserve sheet name and formulas. Coverage must be configured as monthly or year to period.'
      : 'Practice template: 17 columns, header row 1. UTF-8 CSV or Excel with one PO_UPDATED sheet. Dates yyyy-MM-dd, selected month only, up to 10 MiB.'
  };
}
export function coverageLabel(batch) {
  if (!batch?.coverageStart || !batch?.coverageEnd) return '';
  const mode = batch.periodMode === 'YEAR_TO_PERIOD' ? 'Year-to-period snapshot' : 'Selected month data';
  return `${mode} · Normalized transaction dates: ${batch.coverageStart} → ${batch.coverageEnd}. This range does not establish completeness.`;
}
