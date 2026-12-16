import type {Batch,LiveSession,Requirement,Template,Row,Issue} from './live';
import {apiBase,type Source} from './sources';
import {currentTemplate,validId,financeFormats} from './pilot-rules';
import {getBatch,requirementReady,uploadReady} from './pilot-api';
import {excelColumn,issueColumn} from './upload-ux';
const months=['Jan','Feb','Mar','Apr','May','Jun','Jul','Aug','Sep','Oct','Nov','Dec'];
const key=(s:string)=>s.normalize('NFC').trim().replace(/\s+/g,' ').toLowerCase();
// Only a server-normalized ISO date for a uniquely identified field. No guessed Excel epoch.
export function displayCell(row:Row,cell:Row['rawCells'][number]|undefined,headers:string[]):string{
 if(!cell||cell.text==null||cell.text==='')return '—';
 if(cell.cellType!=='n'||!row.normalizedCells||row.normalizedCells.length!==headers.length||!/(date|ngày)/i.test(cell.header))return cell.text;
 const matches=headers.map((h,i)=>key(h)===key(cell.header)?i:-1).filter(i=>i>=0);
 if(matches.length!==1||row.rawCells.filter(c=>key(c.header)===key(cell.header)).length!==1)return cell.text;
 const date=row.normalizedCells[matches[0]];
 if(typeof date!=='string'||!/^\d{4}-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$/.test(date))return cell.text;
 return `${date.slice(8)}-${months[Number(date.slice(5,7))-1]}-${date.slice(0,4)}`;
}
export const cellCoordinate=(column:number,row:number)=>`${excelColumn(column)} / ${row}`;
export function issueCoordinates(row:Row,issues:Issue[]){return [...new Set(issues.map(i=>issueColumn(i,row)).filter((n):n is number=>n!==null))].sort((a,b)=>a-b).map(c=>cellCoordinate(c,row.recordNumber)).join(', ');}
export async function checkNativeXlsx(file:Blob){
 const h=new Uint8Array(await file.slice(0,8).arrayBuffer());
 if([0xd0,0xcf,0x11,0xe0,0xa1,0xb1,0x1a,0xe1].every((n,i)=>h[i]===n))throw Error('Unsupported protected or legacy Excel container. Use an IT-authorized native XLSX export.');
 if(h[0]!==0x50||h[1]!==0x4b||h[2]!==3||h[3]!==4)throw Error('Not a native XLSX workbook.');
}
const ordinary=new Set(['PO_EXPORT','AP_REPORT','RECEIPT_APPLICATION','SUPPLIER_PAYMENT_REGISTER','EX_VND','EX_USD']);
export function canConfirmFinance(s:LiveSession,source:Source,r:Requirement,t:Template,b:Batch,latestId:string|undefined){
 return validId(b.batchId)&&validId(r.requirementId)&&currentTemplate(source,t)&&((ordinary.has(source.code)&&source.scope==='FINANCE_SHARED')||(['nk','trade'].includes(source.family)&&/^SITE_(1000|6000)$/.test(source.scope)))&&s.user.permissions.includes('sources.confirm')&&s.sources.some(x=>x.code===source.code&&x.scope===source.scope)&&r.sourceCode===source.code&&r.scopeCode===source.scope&&r.periodStatus==='OPEN'&&b.requirementId===r.requirementId&&b.batchId===latestId&&b.profile===t.profile&&t.versionNo===(source.code.startsWith('XK_')?990002:990001)&&b.periodMode===(source.snapshot?'AS_OF_SNAPSHOT':'SELECTED_MONTH')&&b.periodStatus==='OPEN'&&b.status==='READY'&&b.jobStatus==='SUCCEEDED'&&b.errorCount===0&&Number.isInteger(b.totalRows)&&b.totalRows>0&&Number.isInteger(b.warningCount)&&b.warningCount>=0&&typeof b.requirementRowVersion==='string'&&/^[A-Za-z0-9+/]{11}=$/.test(b.requirementRowVersion);
}
export async function confirmFinance(s:LiveSession,source:Source,r:Requirement,t:Template,reviewed:Batch,latestId:string|undefined,acceptWarnings:boolean){
 if(!canConfirmFinance(s,source,r,t,reviewed,latestId)||reviewed.warningCount>0&&!acceptWarnings||!await uploadReady(s)||!await requirementReady(s,source,r,t))throw Error('Confirmation unavailable. Refresh and review.');
 const fresh=await getBatch(s,source,r,reviewed.batchId);
 const history=await s.client.request<{items:{batchId:string}[]}>(`${apiBase(source)}/requirements/${r.requirementId}/history?page=1`);
 if(history.items?.[0]?.batchId!==reviewed.batchId)throw Error('A newer upload exists. Review it first.');
 if(!canConfirmFinance(s,source,r,t,fresh,latestId)||fresh.requirementRowVersion!==reviewed.requirementRowVersion||fresh.warningCount!==reviewed.warningCount||fresh.totalRows!==reviewed.totalRows)throw Error('Batch or requirement changed. Review again.');
 const result=await s.client.request<{batchId:string;requirementId:string;alreadyCurrent:boolean}>(`${apiBase(source)}/batches/${reviewed.batchId}/confirm`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({expectedRequirementRowVersion:reviewed.requirementRowVersion,acceptWarnings})});
 if(result?.batchId!==reviewed.batchId||result.requirementId!==r.requirementId||typeof result.alreadyCurrent!=='boolean')throw Error('Confirmation response could not be verified. Check History.');
 return result;
}

// UX preflight only; authoritative validation happens in Worker.
export async function checkFinanceFile(file:File,source:Source){
 const ext=file.name.toLowerCase().split('.').pop();
 if(!financeFormats(source)||ext==='xlsx'){await checkNativeXlsx(file);return;}
 const h=new Uint8Array(await file.slice(0,8).arrayBuffer());
 const zip=h[0]===80&&h[1]===75&&h[2]===3&&h[3]===4;
 const ole=[208,207,17,224,161,177,26,225].every((v,i)=>h[i]===v);
 if(ext==='xlsm'&&zip||ext==='xls'&&ole||ext==='csv'&&!zip&&!ole)return;
 throw Error('File content does not match its extension. Export again from Excel/Oracle.');
}
