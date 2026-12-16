import type {LiveSession} from './live';
import type {Source} from './sources';
import {apiBase} from './sources';
export type ExportState='DISABLED'|'NOT_CONFIRMED'|'READY_TO_RELEASE'|'PERIOD_NOT_OPEN'|'RELEASED'|'NOT_RELEASED'|'NO_SITE_ROWS';
export type ExportStatus={state:ExportState;activeBatchId?:string|null;requiresReason?:boolean;rows1000?:number|null;rows6000?:number|null};
export function exportPath(session:LiveSession,source:Source,period:string){
 if(!session.sources.some(s=>s.code===source.code&&s.scope===source.scope))throw Error('Source unavailable.');
 const p=session.periods[source.code]?.find(x=>x.periodCode===period);
 if(!p||!/^\d+$/.test(p.periodId)||!/^20\d{2}-(0[1-9]|1[0-2])$/.test(period))throw Error('Period unavailable.');
 if(source.code==='PO_EXPORT'&&source.scope==='FINANCE_SHARED')return `${apiBase(source)}/periods/${p.periodId}/export-release`;
 if((source.code==='XK_1000'||source.code==='XK_6000')&&source.scope===`SITE_${source.code.slice(3)}`)return `${apiBase(source)}/periods/${p.periodId}/export-handoff`;
 throw Error('Export handoff source unavailable.');
}
export async function exportStatus(session:LiveSession,source:Source,period:string){
 const path=exportPath(session,source,period);const result=await session.client.request<ExportStatus>(path+(source.code==='PO_EXPORT'?'':'/status'));
 if(!['DISABLED','NOT_CONFIRMED','READY_TO_RELEASE','PERIOD_NOT_OPEN','RELEASED','NOT_RELEASED','NO_SITE_ROWS'].includes(result.state))throw Error('Unknown export release status.');
 return result;
}
export async function releaseExport(session:LiveSession,source:Source,period:string,batch:string,reason:string){
 if(source.code!=='PO_EXPORT'||!session.user.permissions.includes('sources.confirm')||!/^\d+$/.test(batch))throw Error('Release unavailable.');
 const result=await session.client.request<ExportStatus>(exportPath(session,source,period),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({expectedBatchId:batch,reason})});
 if(result.state!=='RELEASED'||result.activeBatchId!==batch)throw Error('Release result not verified. Refresh status before retry.');
 return result;
}
export async function downloadExport(session:LiveSession,source:Source,period:string){
 if(!['XK_1000','XK_6000'].includes(source.code))throw Error('Export download unavailable.');
 const blob=await session.client.download(exportPath(session,source,period));
 if(blob.type!=='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'||!blob.size)throw Error('Invalid export workbook response.');
 const url=URL.createObjectURL(blob);const a=document.createElement('a');a.href=url;a.download=`EXPORT_${source.code.slice(3)}_${period}.xlsx`;a.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
}
