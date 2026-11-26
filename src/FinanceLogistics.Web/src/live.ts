import {apiBase,periodBase,SOURCES,type Source} from './sources';
export type Access={sourceCode:string;scopeCode:string};
export type Period={periodId:string;periodCode:string;status:string};
export type Requirement={requirementId:string;sourceCode:string;scopeCode:string;activeBatchId:string|null;activeVersionNo:number|null;activeBatchStatus:string|null;periodStatus:string};
export type Batch={batchId:string;versionNo:number;status:string;totalRows:number;errorCount:number;warningCount:number;periodMode:string;coverageStart:string|null;coverageEnd:string|null;headers:string[];originalName:string};
export type Template={templateVersionId:string;versionNo:number;headers:string[]};
export type Row={recordNumber:number;rawCells:{ordinal:number;header:string;text:string|null}[]};
export type Issue={severity:string;recordNumber:number|null;columnName:string|null;message:string};
export type History={batchId:string;versionNo:number;status:string;originalName:string;isCurrent:boolean;totalRows:number;uploadedAtUtc:string};
export type Page<T>={page:number;pageSize:number;total:number;items:T[]};
type Client={restore():Promise<unknown>;me():Promise<{displayName:string;roles:string[]}>;sources():Promise<Access[]>;request<T>(path:string):Promise<T>;download(path:string):Promise<Blob>};
export type LiveSession={client:Client;user:{displayName:string;roles:string[]};sources:Source[];periods:Record<string,Period[]>;unavailable:string[]};
export async function connect():Promise<LiveSession>{
 if(location.protocol!=='https:'||!location.pathname.startsWith('/portal-preview/'))throw new Error('Open the preview on the existing HTTPS application after signing in.');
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
 const req=reqs.find(r=>r.sourceCode===source.code&&r.scopeCode===source.scope);if(!req)return null;
 const [templates,history,batch]=await Promise.all([c.request<Template[]>(`${base}/templates`),c.request<Page<History>>(`${base}/requirements/${encodeURIComponent(req.requirementId)}/history?page=1`),req.activeBatchId?c.request<Batch>(`${base}/batches/${encodeURIComponent(req.activeBatchId)}`):Promise.resolve(null)]);
 return {req,templates,history,batch};
}
export type Detail=NonNullable<Awaited<ReturnType<typeof getDetail>>>;
export function readRows(session:LiveSession,source:Source,id:string,page=1){return session.client.request<Page<Row>>(`${apiBase(source)}/batches/${encodeURIComponent(id)}/rows?page=${page}`);}
export function readIssues(session:LiveSession,source:Source,id:string,page=1){return session.client.request<Page<Issue>>(`${apiBase(source)}/batches/${encodeURIComponent(id)}/issues?page=${page}`);}
export async function downloadTemplate(session:LiveSession,source:Source,t:Template){if(!['nk','trade'].includes(source.family))throw new Error('Template file endpoint is not available for this source.');const blob=await session.client.download(`${apiBase(source)}/templates/${encodeURIComponent(t.templateVersionId)}/file`);const url=URL.createObjectURL(blob);const a=document.createElement('a');a.href=url;a.download=`${source.label.replace(/ /g,'_')}_${source.workspace.replace(/ /g,'_')}_v${t.versionNo}.xlsx`;a.click();setTimeout(()=>URL.revokeObjectURL(url),1000);}
