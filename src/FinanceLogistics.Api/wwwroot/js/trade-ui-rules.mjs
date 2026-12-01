export {canConfirm,needsPolling} from './po-ui-rules.mjs';
export function previewCells(row,headers){return row.normalizedCells??headers.map(()=>row.rowKind==='DATA'?'Not normalized':null);}
export function permittedTradeProfile(source,profile){return profile===`${source}_HEADER1_V4` || (source==='XK_1000'||source==='XK_6000')&&profile===`${source}_HEADER1_V6_MONTHLY`;}
export function templatePresentation(template){return {label:`${template?.profile||'No template'} · version ${template?.versionNo??''}`,accept:'.xlsx',allowCsvDownload:false,hint:template?.profile?.endsWith('_HEADER1_V6_MONTHLY')?'Export (31 columns): header row 1, data from row 2. Created Date determines the selected month. No Invoice Rate column.':template?.profile?.endsWith('_HEADER1_V4')?'Header row 1; data starts on row 2. Select the correct V4 template. Do not add descriptive rows or merged cells.':template?.profile?.startsWith('PIN_TEST_')?'Pin Test: preserve rows and characters; no deduplication or inferred dates.':'Use the correct XLSX sheet and column names. Unknown or duplicate headers cause errors. Formula caches are read without recalculation.'};}
export function coverageLabel(batch){if(batch?.periodMode==='AS_OF_SNAPSHOT')return 'Pin Test snapshot; rows are not filtered by authorization date.';return batch?.coverageStart&&batch?.coverageEnd?`Data dates: ${batch.coverageStart} → ${batch.coverageEnd}; report source completeness has not been verified.`:'';}

export function policyLabel(policy){
 if(policy.periodMode==='AS_OF_SNAPSHOT')return 'Submit the complete Pin Test snapshot; do not filter by authorization or expiry date.';
 const modes={EXPLICIT_RANGE:'Configured Range',YEAR_TO_PERIOD:'Year to Date',SELECTED_MONTH:'Selected Month'};
 const dates={DeclarationDate:'Declaration Date',IssuedDate:'Issued Date',CreatedDate:'Created Date',ReceiptDate:'Receipt Date',InvoiceDate:'Invoice Date'};
 return `${modes[policy.periodMode]||'Data Coverage'}: ${dates[policy.coverageProperty]||'Configured Date Field'} from ${policy.coverageStart} to before ${policy.coverageEndExclusive}. Submit a complete replacement snapshot when correcting data.`;
}
