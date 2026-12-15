import {apiBase,periodBase,SOURCES,type Source} from './sources';
import {templateFileName} from './upload-ux';
export type Access={sourceCode:string;scopeCode:string};
export type Period={periodId:string;periodCode:string;status:string};
export type Requirement={requirementId:string;periodId:string;sourceCode:string;scopeCode:string;activeBatchId:string|null;activeVersionNo:number|null;activeBatchStatus:string|null;periodStatus:string};
export type Batch={batchId:string;requirementId:string;profile:string;requirementRowVersion:string;jobStatus:string|null;jobErrorCode:string|null;periodStatus:string;versionNo:number;status:string;totalRows:number;errorCount:number;warningCount:number;periodMode:string;coverageStart:string|null;coverageEnd:string|null;headers:string[];originalName:string};
export type Template={templateVersionId:string;versionNo:number;profile:string;headers:string[]};
export type Row={recordNumber:number;sheetName:string;rowKind?:string;kind?:string;normalizedCells?:string[]|null;rawCells:{ordinal:number;header:string;text:string|null;cellReference?:string|null;cellType?:string}[]};
export type Issue={severity:string;issueCode:string;recordNumber:number|null;columnName:string|null;message:string;sheetName:string|null};
export type History={batchId:string;versionNo:number;status:string;originalName:string;isCurrent:boolean;totalRows:number;uploadedAtUtc:string;uploadedBy?:string|null};
export type Page<T>={page:number;pageSize:number;total:number;items:T[]};
export type Client={restore():Promise<unknown>;me():Promise<User>;sources():Promise<Access[]>;request<T>(path:string,options?:RequestInit):Promise<T>;download(path:string):Promise<Blob>};
export type User={userId:string;displayName:string;roles:string[];sites:string[];permissions:string[]};
export type LiveSession={client:Client;user:User;sources:Source[];periods:Record<string,Period[]>;unavailable:string[]};
export async function connect():Promise<LiveSession>{
 if((location.protocol!=='https:'&&!(location.protocol==='http:'&&location.hostname.toLowerCase()==='vnsgnwapp1.aap.intra.acer.com'))||!location.pathname.startsWith('/portal-preview/'))throw new Error('Open the preview on the configured FinanceLogistics application after signing in.');
 // Reuse the deployed legacy session client. No credential storage or business writes.
 const path='/js/api-client.mjs';const mod=await import(/* @vite-ignore */ path) as {createIdentityClient:()=>Client};
 const client=mod.createIdentityClient();await client.restore();const user=await client.me();const access=await client.sources();
 const sources=SOURCES.filter(s=>access.some(a=>a.sourceCode===s.code&&a.scopeCode===s.scope));
 const periods:Record<string,Period[]>={},unavailable:string[]=[];
 await Promise.all(sources.map(async s=>{try{periods[s.code]=await client.request<Period[]>(periodBase(s));}catch{unavailable.push(s.code);periods[s.code]=[];}}));
 return {client,user,sources,periods,unavailable};
}
export async function getDetail(session:LiveSession,source:Source,period:string){
 const p=session.periods[source.code]?.find(x=>x.periodCode===period); if(!p)return null;
 const base=apiBase(source),c=session.client;
 const reqs=await c.request<Requirement[]>(`${periodBase(source)}/${encodeURIComponent(p.periodId)}/requirements`);
 const req=reqs.find(r=>r.sourceCode===source.code&&r.scopeCode===source.scope&&r.periodId===p.periodId);if(!req)return null;
 const [templates,history,batch]=await Promise.all([c.request<Template[]>(`${base}/templates`),c.request<Page<History>>(`${base}/requirements/${encodeURIComponent(req.requirementId)}/history?page=1`),req.activeBatchId?c.request<Batch>(`${base}/batches/${encodeURIComponent(req.activeBatchId)}`):Promise.resolve(null)]);
 if(batch&&(batch.requirementId!==req.requirementId||batch.batchId!==req.activeBatchId))throw new Error('Active batch context mismatch.');
 return {req,templates,history,batch};
}
export type Detail=NonNullable<Awaited<ReturnType<typeof getDetail>>>;
export function readRows(session:LiveSession,source:Source,id:string,page=1){return session.client.request<Page<Row>>(`${apiBase(source)}/batches/${encodeURIComponent(id)}/rows?page=${page}`);}
export function readIssues(session:LiveSession,source:Source,id:string,page=1){return session.client.request<Page<Issue>>(`${apiBase(source)}/batches/${encodeURIComponent(id)}/issues?page=${page}`);}
export async function downloadReleasedPo(session:LiveSession,source:Source,period:string){
 if(source.family!=='nk'||!session.sources.some(s=>s.code===source.code&&s.scope===source.scope))throw new Error('Source unavailable.');
 const p=session.periods[source.code]?.find(x=>x.periodCode===period);
 if(!p||!/^\d+$/.test(p.periodId)||!/^20\d{2}-(0[1-9]|1[0-2])$/.test(period))throw new Error('Period unavailable.');
 const blob=await session.client.download(`${apiBase(source)}/periods/${encodeURIComponent(p.periodId)}/po-handoff`);
 if(blob.type!=='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'||blob.size===0)throw new Error('Invalid release download response.');
 const url=URL.createObjectURL(blob);const a=document.createElement('a');a.href=url;a.download=`Import_${source.code.slice(3)}_${period}.xlsx`;a.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
}
export async function downloadTemplate(session:LiveSession,source:Source,t:Template,period:string,layout?:'compact'|'legacy'){
 if(!session.sources.some(s=>s.code===source.code&&s.scope===source.scope))throw Error('Source unavailable.');
 const name=templateFileName(source.label,source.workspace,period).replace(/\.xlsx$/,layout?`_${layout}.xlsx`:".xlsx");
 const blob=await session.client.download(`${apiBase(source)}/templates/${encodeURIComponent(t.templateVersionId)}/file${layout?`?layout=${layout}`:""}`);
 if(blob.type!=='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'||blob.size===0)throw Error('Invalid template response.');
 const url=URL.createObjectURL(blob);const a=document.createElement('a');a.href=url;a.download=name;a.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
}
