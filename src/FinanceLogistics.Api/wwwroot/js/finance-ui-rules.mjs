export { canConfirm, needsPolling } from './po-ui-rules.mjs';
export function previewCells(row,headers){return row.normalizedCells??headers.map(()=>row.rowKind==='DATA'?'Not normalized':null);}
export function templatePresentation(template){return {
  label:`${template?.profile||'No template'} · version ${template?.versionNo??''}`,
  accept:'.xlsx',allowCsvDownload:false,
  hint:'Upload the native XLSX workbook. Preserve sheets, headers, subtotal rows and formulas; do not rename XLS to XLSX. DEV templates are for testing; coverage is configured per source.'
};}
export function coverageLabel(batch){
  if(!batch?.coverageStart||!batch?.coverageEnd)return '';
  const labels={SELECTED_MONTH:'Selected Month',YEAR_TO_PERIOD:'Year to Period',EXPLICIT_RANGE:'Custom Date Range'};
  return `${labels[batch.periodMode]||batch.periodMode} · Transaction dates read: ${batch.coverageStart} → ${batch.coverageEnd}. This range does not establish completeness or cross-source reconciliation.`;
}
