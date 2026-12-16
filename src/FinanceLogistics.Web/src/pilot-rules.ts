import type {Source} from './sources';
import type {Batch, Template, Requirement} from './live';
export const profiles: Readonly<Record<string,string>> = {
 PO_UPDATED:'PO_FINANCE_XLSX_V2_PRODUCT_LINE', PO_EXPORT:'PO_EXPORT_XLSX_V1_MONTHLY', AP_REPORT:'AP_ORACLE_XXAPR017_V1',
 RECEIPT_APPLICATION:'RA_ORACLE_XXARR019_V3_MONTHLY', SUPPLIER_PAYMENT_REGISTER:'PAYMENT_ORACLE_XXAPR015_V1',
 EX_VND:'EX_VND_WORKBOOK_V2', EX_USD:'EX_USD_WORKBOOK_V2', NK_1000:'NK_1000_HEADER1_44_V7', NK_6000:'NK_6000_HEADER1_31_V5',
 XK_1000:'XK_1000_HEADER1_V7_CONTROLLED',XK_6000:'XK_6000_HEADER1_V7_CONTROLLED',
 OTHER_IMPORT_1000:'OTHER_IMPORT_1000_HEADER1_V6_MONTHLY',OTHER_IMPORT_6000:'OTHER_IMPORT_6000_HEADER1_V6_MONTHLY',
 OTHER_EXPORT_1000:'OTHER_EXPORT_1000_HEADER1_V6_MONTHLY',OTHER_EXPORT_6000:'OTHER_EXPORT_6000_HEADER1_V6_MONTHLY',PIN_TEST_1000:'PIN_TEST_1000_HEADER1_V6_SNAPSHOT'
};
export const validId=(s:unknown):s is string=>typeof s==='string'&&/^[1-9][0-9]{0,18}$/.test(s);
export function currentTemplate(source:Source,t:Template){return validId(t.templateVersionId)&&profiles[source.code]===t.profile;}
export function canUpload(source:Source,req:Requirement|null,template:Template|undefined,permissions:string[],ready:boolean){return ready===true&&permissions.includes('sources.upload')&&!!req&&validId(req.requirementId)&&req.periodStatus==='OPEN'&&req.sourceCode===source.code&&req.scopeCode===source.scope&&!!template&&currentTemplate(source,template);}
export const financeFormats=(source:Source)=>source.family==='po'||(source.family==='finance'&&source.code!=='PO_EXPORT');
export function workbookError(file:{name:string;size:number}|null,source?:Source){const multi=!!source&&financeFormats(source);if(!file)return 'Select a workbook.';if(!(multi?/\.(xlsx|xls|xlsm|csv)$/i:/\.xlsx$/i).test(file.name))return multi?'Use XLSX, XLS, XLSM or CSV.':'Use a native XLSX workbook.';if(file.size<=0||file.size>10*1024*1024)return 'Workbook must be between 1 byte and 10 MiB.';return '';}
export function pending(b:Pick<Batch,'status'|'jobStatus'>){return b.jobStatus!=='FAILED'&&(['RECEIVED','VALIDATING'].includes(b.status)||['QUEUED','RUNNING'].includes(b.jobStatus??''));}
