import type {LiveSession} from './live';
import type {Source} from './sources';
import {apiBase} from './sources';
import {exportStatus} from './export-handoff';
import {parseHandoffStatus,type HandoffState} from './upload-ux';

export const isExportSite=(source:Source)=>source.code==='XK_1000'||source.code==='XK_6000';
export function siteReleaseGate(source:Source,state:HandoffState|null){
 const xk=isExportSite(source),managed=xk||source.family==='nk';
 return {managed,download:managed&&state==='RELEASED',submission:!managed||state==='RELEASED'};
}
export type ImportHandoffInfo={state:HandoffState;rowCount:number|null};
export async function readImportHandoffInfo(session:LiveSession,source:Source,period:string):Promise<ImportHandoffInfo>{
 if(source.family!=='nk'||!session.sources.some(s=>s.code===source.code&&s.scope===source.scope))return {state:'UNAVAILABLE',rowCount:null};
 const p=session.periods[source.code]?.find(x=>x.periodCode===period);
 if(!p||!/^\d+$/.test(p.periodId))return {state:'UNAVAILABLE',rowCount:null};
 const result=await session.client.request<unknown>(`${apiBase(source)}/periods/${p.periodId}/po-handoff/status`);
 const state=parseHandoffStatus(result,p.periodId,source.code);
 const value=(result as {rowCount?:unknown}|null)?.rowCount;
 const rowCount=typeof value==='number'&&Number.isSafeInteger(value)&&((state==='RELEASED'&&value>0)||(state==='NO_SITE_ROWS'&&value===0))?value:null;
 return {state,rowCount};
}
export async function readImportHandoff(session:LiveSession,source:Source,period:string):Promise<HandoffState>{
 return (await readImportHandoffInfo(session,source,period)).state;
}
export function releaseTotal(a:number|null|undefined,b:number|null|undefined):number|null{
 return typeof a==='number'&&Number.isSafeInteger(a)&&a>=0&&typeof b==='number'&&Number.isSafeInteger(b)&&b>=0&&Number.isSafeInteger(a+b)?a+b:null;
}
export function releaseLabel(state:string|null|undefined):string{
 switch(state){case 'RELEASED':return 'Released';case 'READY_TO_RELEASE':return 'Ready to release';case 'NOT_CONFIRMED':case 'NOT_RELEASED':return 'Not released';case 'NO_SITE_ROWS':return 'No data for this site';case 'PERIOD_NOT_OPEN':return 'Period closed';case 'DISABLED':case 'UNAVAILABLE':return 'Unavailable';default:return 'Check required';}
}
export async function readSiteHandoff(session:LiveSession,source:Source,period:string):Promise<HandoffState>{
 if(source.family==='nk')return readImportHandoff(session,source,period);
 if(!isExportSite(source))return 'RELEASED';
 const {state}=await exportStatus(session,source,period);
 return state==='RELEASED'||state==='NO_SITE_ROWS'||state==='NOT_RELEASED'?state:'UNAVAILABLE';
}
