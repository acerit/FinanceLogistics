export { canConfirm, needsPolling } from './po-ui-rules.mjs';
export function previewCells(row,headers){return row.normalizedCells??headers.map(()=>row.rowKind==='DATA'?'Not normalized':null);}
export function permittedNkProfile(source,profile){
  if(source==='NK_1000')return ['NK_1000_HEADER1_44_V5','NK_1000_HEADER1_43_V6','NK_1000_HEADER1_44_V7'].includes(profile);
  if(source==='NK_6000')return ['NK_6000_HEADER1_V4','NK_6000_HEADER1_31_V5'].includes(profile);
  return false;
}
export function templatePresentation(template){return {
  label:`${template?.profile||'No template'} · version ${template?.versionNo??''}`,
  accept:'.xlsx',allowCsvDownload:false,
  hint:template?.profile==='NK_1000_HEADER1_44_V7' ? 'Import Site 1000 (44 columns): header row 1, data from row 2. Product Line is optional; Has EEC uses Y/N or blank according to the requirement. Selected month only; Source must be AGBS.' : template?.profile==='NK_6000_HEADER1_31_V5' ? 'Import Site 6000 (31 columns): header row 1, data from row 2. Product Line is optional; no Has EEC column. Selected month only; Source must be CSS.' : template?.profile==='NK_1000_HEADER1_43_V6' ? 'Import Site 1000 (43 columns): header row 1, data from row 2; Has EEC uses Y/N or blank according to the requirement.' : template?.profile==='NK_1000_HEADER1_44_V5' ? 'Import Site 1000 (44 columns): header row 1, data from row 2. Do not rename, reorder or restore the 12 removed columns. Removed fields are not automatically populated; output mapping is subject to business approval.' : template?.profile?.endsWith('_HEADER1_V4') ? 'Import Site 6000 (30 columns): header row 1, data from row 2. Do not merge header cells. Finance PO data is not populated automatically.' : template?.profile?.endsWith('_WORKBOOK_V2') ? 'Import V2: reads saved formula caches without recalculation or external links. Verify cached values before submitting the snapshot. Preserve the sheet and 56 columns.' : 'Upload a native XLSX workbook using the correct sheet, header row and 56 columns. Do not rename XLS to XLSX. DEV templates are for testing; coverage is configured per source.'
};}
export function coverageLabel(batch){
  if(!batch?.coverageStart||!batch?.coverageEnd)return '';
  const labels={SELECTED_MONTH:'Selected Month',YEAR_TO_PERIOD:'Year to Period',EXPLICIT_RANGE:'Custom Date Range'};
  return `${labels[batch.periodMode]||batch.periodMode} · Normalized transaction dates: ${batch.coverageStart} → ${batch.coverageEnd}. This range does not establish completeness or cross-source reconciliation.`;
}
