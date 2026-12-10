import {apiBase,type Source} from './sources';
import type {Batch,LiveSession,Template,Requirement} from './live';
import {canUpload,validId,workbookError} from './pilot-rules';
export async function uploadReady(session:LiveSession):Promise<boolean>{
 try{const r=await session.client.request<{uploadEnabled:boolean}>('/api/react-pilot/readiness');return r?.uploadEnabled===true;}catch{return false;}
}
export type Readiness={allowed:boolean;reason:string;correlationId?:string;httpStatus?:number};
export async function requirementStatus(session:LiveSession,source:Source,req:Requirement,t:Template):Promise<Readiness>{
 if(!validId(req.requirementId)||!validId(t.templateVersionId)||req.sourceCode!==source.code||req.scopeCode!==source.scope||!session.sources.some(s=>s.code===source.code&&s.scope===source.scope))return {allowed:false,reason:'INVALID_CONTEXT'};
 try{
  const q=new URLSearchParams({requirementId:req.requirementId,sourceCode:source.code,scopeCode:source.scope,templateVersionId:t.templateVersionId});
  const r=await session.client.request<{contract?:string;uploadEnabled:boolean;reason?:string;correlationId?:string;requirementId?:string;templateVersionId?:string;sourceCode?:string;scopeCode?:string;periodCode?:string}>(`/api/react-pilot/readiness?${q}`);
  const correlationId=typeof r?.correlationId==='string'?r.correlationId:undefined;
  if(r?.contract!=='UPLOAD_V2')return {allowed:false,reason:'API_VERSION_MISMATCH',correlationId};
  if(r.uploadEnabled!==true)return {allowed:false,reason:typeof r.reason==='string'?r.reason:'REQUIREMENT_LOCKED',correlationId};
  if(r.reason!=='READY'||r.requirementId!==req.requirementId||r.templateVersionId!==t.templateVersionId||r.sourceCode!==source.code||r.scopeCode!==source.scope||!/^20\d{2}-(0[1-9]|1[0-2])$/.test(r.periodCode??''))return {allowed:false,reason:'READINESS_CONTEXT_MISMATCH',correlationId};
  // Cross-check the authorized period list when present (production sessions always contain it).
  const period=session.periods?.[source.code]?.find(p=>p.periodId===req.periodId);
  if(!period||period.periodCode!==r.periodCode||period.status!=='OPEN')return {allowed:false,reason:'READINESS_PERIOD_MISMATCH',correlationId};
  return {allowed:true,reason:'READY',correlationId};
 }catch(e){const f=e as {code?:string;correlationId?:string;status?:number};return {allowed:false,reason:typeof f?.code==='string'?f.code:'READINESS_REQUEST_FAILED',correlationId:typeof f?.correlationId==='string'?f.correlationId:undefined,...(typeof f?.status==='number'&&f.status>0?{httpStatus:f.status}:{})};}
}
export async function requirementReady(session:LiveSession,source:Source,req:Requirement,t:Template):Promise<boolean>{return (await requirementStatus(session,source,req,t)).allowed;}
export async function getBatch(session:LiveSession,source:Source,req:Requirement,id:string){
 if(!validId(id))throw Error('Invalid batch identity.');
 const b=await session.client.request<Batch>(`${apiBase(source)}/batches/${id}`);
 if(b.batchId!==id||b.requirementId!==req.requirementId)throw Error('Batch context mismatch.');return b;
}
export async function uploadWorkbook(session:LiveSession,source:Source,req:Requirement,t:Template,file:File){
 if(!session.sources.some(s=>s.code===source.code&&s.scope===source.scope)||!canUpload(source,req,t,session.user.permissions,await uploadReady(session))||!await requirementReady(session,source,req,t))throw Error('Upload is not enabled for this source and environment.');
 const err=workbookError(file,source);if(err)throw Error(err);
 const hash=Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',await file.arrayBuffer()))).map(n=>n.toString(16).padStart(2,'0')).join('');
 const key=`react-pilot:pending:${session.user.userId}:${source.code}:${req.requirementId}:${t.templateVersionId}:${file.name}:${hash}`;
 const clientId=sessionStorage.getItem(key)||crypto.randomUUID();sessionStorage.setItem(key,clientId);
 const form=new FormData();form.append('file',file);form.append('templateVersionId',t.templateVersionId);form.append('clientUploadId',clientId);
 const result=await session.client.request<{batchId:string;status:string;versionNo:number}>(`${apiBase(source)}/requirements/${req.requirementId}/uploads`,{method:'POST',body:form});
 if(!validId(result?.batchId))throw Error('Upload response could not be verified. Refresh history.');
 sessionStorage.removeItem(key);return result;
}
